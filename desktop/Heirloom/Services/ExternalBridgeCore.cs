using System.Diagnostics;

namespace Heirloom.Services;

public sealed record CursorDetectResult(
    bool Installed,
    string? Path,
    string DownloadUrl,
    string Detail);

public sealed record GrokBotPlan(
    bool OptedIn,
    bool Confirmed,
    bool MayLeaveLocalTwin,
    string TwinLead,
    string ConfirmPrompt);

public sealed record CursorHandoff(
    bool Ready,
    string Folder,
    string BriefPath,
    string Brief,
    string TwinLead,
    bool CursorInstalled,
    string DownloadUrl);

/// <summary>
/// Optional Grok Bot and Cursor bridges for Heirloom Unbound.
/// Both stay off until the owner opts in, and context never leaves the local Twin without confirmation.
/// </summary>
public static class ExternalBridgeCore
{
    public const string CursorDownloadUrl = "https://cursor.com/download";
    public const string GrokBotHomeUrl = "https://grok.com";

    public static readonly string[] CursorCandidatePaths =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "cursor", "Cursor.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Cursor", "Cursor.exe"),
        "/usr/bin/cursor",
        "/usr/local/bin/cursor",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "cursor"),
    ];

    public static CursorDetectResult DetectCursor(IEnumerable<string>? extraCandidates = null, Func<string, bool>? exists = null)
    {
        var customExists = exists is not null;
        exists ??= File.Exists;
        foreach (var path in CursorCandidatePaths.Concat(extraCandidates ?? []))
        {
            if (!string.IsNullOrWhiteSpace(path) && exists(path))
            {
                return new CursorDetectResult(true, path, CursorDownloadUrl, "Cursor is installed on this computer.");
            }
        }

        if (customExists)
        {
            return new CursorDetectResult(
                false,
                null,
                CursorDownloadUrl,
                "Cursor is not installed. You can download it from the official Cursor site when you want this workstation tool.");
        }

        var onPath = FindOnPath("cursor") ?? FindOnPath("cursor.exe");
        if (onPath is not null)
        {
            return new CursorDetectResult(true, onPath, CursorDownloadUrl, "Cursor is installed on this computer.");
        }

        return new CursorDetectResult(
            false,
            null,
            CursorDownloadUrl,
            "Cursor is not installed. You can download it from the official Cursor site when you want this workstation tool.");
    }

    public static GrokBotPlan PlanGrokConnect(bool optedIn, bool confirmed)
    {
        if (!optedIn)
        {
            return new GrokBotPlan(
                false,
                false,
                false,
                "Grok Bot stays off until you opt in. Your local Twin stays private and in charge.",
                "Connect Grok Bot? Nothing leaves this Twin until you confirm.");
        }

        if (!confirmed)
        {
            return new GrokBotPlan(
                true,
                false,
                false,
                "Grok Bot is opted in, but I will not prepare a note until you confirm this turn.",
                "Prepare a Grok Bot note for this sitting? Free tier first. Paid only if you choose to upgrade. Your local Twin stays private and in charge. Nothing is sent until you open Grok Bot and paste the note.");
        }

        return new GrokBotPlan(
            true,
            true,
            true,
            "You confirmed. I prepared a Grok Bot note on this computer. Open Grok Bot when you are ready. The Twin stays the voice of Heirloom Unbound.",
            "Confirmed for this turn only.");
    }

    public static bool MayLeaveLocalTwin(bool grokOptIn, bool userConfirmedThisTurn) =>
        grokOptIn && userConfirmedThisTurn;

    public static CursorHandoff PrepareHandoff(
        string projectRoot,
        string goal,
        string? lastTwinReply = null,
        CursorDetectResult? detect = null)
    {
        detect ??= DetectCursor();
        var folder = Path.Combine(projectRoot, "cursor-handoff");
        var brief = BuildBrief(goal, lastTwinReply, detect);
        var lead = detect.Installed
            ? "I prepared a Cursor task brief in a project folder. Open that folder in Cursor when you are ready."
            : "Cursor is not installed. I still wrote the task brief. Download Cursor from the official site, then open the folder.";
        return new CursorHandoff(true, folder, Path.Combine(folder, "TASK_BRIEF.md"), brief, lead, detect.Installed, detect.DownloadUrl);
    }

    public static CursorHandoff WriteHandoff(
        string projectRoot,
        string goal,
        string? lastTwinReply = null,
        CursorDetectResult? detect = null)
    {
        var plan = PrepareHandoff(projectRoot, goal, lastTwinReply, detect);
        Directory.CreateDirectory(plan.Folder);
        File.WriteAllText(plan.BriefPath, plan.Brief);
        return plan;
    }

    public static string BuildBrief(string goal, string? lastTwinReply, CursorDetectResult detect)
    {
        var reply = string.IsNullOrWhiteSpace(lastTwinReply) ? "(none)" : lastTwinReply.Trim();
        return
            "# Heirloom Unbound · Cursor handoff\n\n"
            + "This brief was prepared by the local Twin. Vault text stays on this computer unless the owner copied it here.\n\n"
            + "## Goal\n\n"
            + (string.IsNullOrWhiteSpace(goal) ? "Build the app the owner described." : goal.Trim())
            + "\n\n## Last Twin note\n\n"
            + reply
            + "\n\n## Cursor\n\n"
            + (detect.Installed ? "Installed: " + detect.Path : "Not installed. Download: " + detect.DownloadUrl)
            + "\n\n## Rules\n\n"
            + "- Local models first.\n"
            + "- Do not publish or deploy unless the owner asks.\n"
            + "- Keep the product name Heirloom Unbound.\n";
    }

    public static string BuildGrokBrief(string goal, string? lastTwinReply)
    {
        var reply = string.IsNullOrWhiteSpace(lastTwinReply) ? "(none)" : lastTwinReply.Trim();
        return
            "# Heirloom Unbound · Grok Bot handoff\n\n"
            + "This note was prepared by the local Twin. Vault text stays on this computer unless the owner copied it here.\n\n"
            + "## Goal\n\n"
            + (string.IsNullOrWhiteSpace(goal) ? "Help with the sitting the owner described." : goal.Trim())
            + "\n\n## Last Twin note\n\n"
            + reply
            + "\n\n## Rules\n\n"
            + "- Local models first.\n"
            + "- The Twin stays the voice of Heirloom Unbound.\n"
            + "- Free Grok Bot tier first. Paid only if the owner chooses to upgrade.\n";
    }

    public static CursorHandoff WriteGrokHandoff(string projectRoot, string goal, string? lastTwinReply = null)
    {
        var folder = Path.Combine(projectRoot, "grok-handoff");
        Directory.CreateDirectory(folder);
        var brief = BuildGrokBrief(goal, lastTwinReply);
        var briefPath = Path.Combine(folder, "TASK_BRIEF.md");
        File.WriteAllText(briefPath, brief);
        return new CursorHandoff(
            true,
            folder,
            briefPath,
            brief,
            PlanGrokConnect(true, true).TwinLead,
            true,
            GrokBotHomeUrl);
    }

    public static bool TryOpenDownloadPage(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindOnPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore unreadable PATH entries.
            }
        }

        return null;
    }
}
