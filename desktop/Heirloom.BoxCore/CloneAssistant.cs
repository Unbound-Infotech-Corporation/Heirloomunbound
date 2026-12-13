using System.Text.Json;
using System.Text.RegularExpressions;

namespace Heirloom.BoxCore;

public static class CloneIcons
{
    public const string DefaultId = "gilded-bust";

    public static readonly string[] Bundled = ["gilded-bust", "bronze-mask", "twin-echo"];

    public static string Normalize(string? id)
    {
        var key = (id ?? "").Trim().ToLowerInvariant();
        return Bundled.Contains(key) ? key : DefaultId;
    }
}

public static class CloneChrome
{
    /// <summary>The default twin has no Delete control. The server still refuses the call.</summary>
    public static bool ShowDelete(bool isDefault) => !isDefault;
}

public static class CloneMic
{
    public static bool Capture(bool toggleLatched, bool held) => toggleLatched || held;

    /// <summary>Push-to-talk sends the transcript. A latched microphone leaves it in the box.</summary>
    public static bool SendOnRelease(bool releasedFromHold, bool toggleLatched) =>
        releasedFromHold && !toggleLatched;
}

public sealed record CloneRosterItem(
    string Id,
    string Name,
    string Icon,
    bool IsDefault,
    bool Enabled,
    string DocumentsFolder);

public sealed record CloneApproval(string Id, string Label, string Reason, bool Explicit, string Status);

public sealed record CloneTurnView(
    string Reply,
    IReadOnlyList<string> Activity,
    IReadOnlyList<CloneApproval> Approvals,
    IReadOnlyList<HostPlan> HostActions);

public sealed record HostPlan(
    string Op,
    string Summary,
    bool Explicit,
    IReadOnlyDictionary<string, string> Args,
    string? LaunchFile,
    string? LaunchArguments);

public sealed record HostDecision(HostPlan? Plan, string Error);

public interface IHostShell
{
    void Start(string file, string arguments);

    void OpenUrl(string url);

    void WriteText(string path, string text);

    void CopyFile(string source, string dest);

    void MoveFile(string source, string dest);

    void DeleteFile(string path);

    void WriteClipboard(string text);

    string ReadClipboard();

    byte[] CaptureScreen();
}

public static class CloneRoster
{
    public static IReadOnlyList<CloneRosterItem> Parse(string? json)
    {
        var items = new List<CloneRosterItem>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return items;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("clones", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var row in list.EnumerateArray())
        {
            var id = Text(row, "clone_id");
            if (id.Length == 0)
            {
                id = Text(row, "assistant_id");
            }

            if (id.Length == 0)
            {
                continue;
            }

            var enabled = !row.TryGetProperty("enabled", out var flag) || flag.ValueKind != JsonValueKind.False;
            items.Add(new CloneRosterItem(
                id,
                Text(row, "name").Length == 0 ? "Clone" : Text(row, "name"),
                Text(row, "icon"),
                row.TryGetProperty("is_default", out var def) && def.ValueKind == JsonValueKind.True,
                enabled,
                Text(row, "documents_folder")));
        }

        return items;
    }

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
}

public static class CloneTurn
{
    public static CloneTurnView Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new CloneTurnView("", [], [], []);
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var activity = new List<string>();
        if (root.TryGetProperty("activity", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                var label = row.TryGetProperty("label", out var text) ? text.GetString() ?? "" : "";
                if (label.Length > 0)
                {
                    activity.Add(label);
                }
            }
        }

        return new CloneTurnView(
            root.TryGetProperty("reply", out var reply) ? reply.GetString() ?? "" : "",
            activity,
            ReadApprovals(root),
            ReadHostActions(root));
    }

    public static IReadOnlyList<CloneApproval> ReadApprovals(JsonElement root)
    {
        var cards = new List<CloneApproval>();
        if (!root.TryGetProperty("approvals", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return cards;
        }

        foreach (var row in list.EnumerateArray())
        {
            var id = row.TryGetProperty("approval_id", out var raw) ? raw.GetString() ?? "" : "";
            if (id.Length == 0)
            {
                continue;
            }

            cards.Add(new CloneApproval(
                id,
                row.TryGetProperty("label", out var label) ? label.GetString() ?? "Approve" : "Approve",
                row.TryGetProperty("reason", out var reason) ? reason.GetString() ?? "" : "",
                row.TryGetProperty("explicit", out var explicitFlag) && explicitFlag.ValueKind == JsonValueKind.True,
                row.TryGetProperty("status", out var status) ? status.GetString() ?? "pending" : "pending"));
        }

        return cards;
    }

    public static HostDecision ReadDecision(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new HostDecision(null, "");
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("host_action", out var action) || action.ValueKind != JsonValueKind.Object)
        {
            var result = root.TryGetProperty("result", out var line) ? line.GetString() ?? "" : "";
            return new HostDecision(null, result);
        }

        var op = action.TryGetProperty("op", out var name) ? name.GetString() ?? "" : "";
        var args = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (action.TryGetProperty("args", out var bag) && bag.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in bag.EnumerateObject())
            {
                args[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : prop.Value.ToString();
            }
        }

        return CloneHost.TryPlan(op, args, Roots(args));
    }

    private static IReadOnlyList<HostPlan> ReadHostActions(JsonElement root)
    {
        var plans = new List<HostPlan>();
        if (!root.TryGetProperty("host_actions", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return plans;
        }

        foreach (var action in list.EnumerateArray())
        {
            var op = action.TryGetProperty("op", out var name) ? name.GetString() ?? "" : "";
            var args = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (action.TryGetProperty("args", out var bag) && bag.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in bag.EnumerateObject())
                {
                    args[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : prop.Value.ToString();
                }
            }

            var decision = CloneHost.TryPlan(op, args, Roots(args));
            if (decision.Plan is not null)
            {
                plans.Add(decision.Plan);
            }
        }

        return plans;
    }

    private static IReadOnlyList<string> Roots(IReadOnlyDictionary<string, string?> args)
    {
        if (args.TryGetValue("folder", out var folder) && !string.IsNullOrWhiteSpace(folder))
        {
            return [folder];
        }

        return [];
    }
}

public static class CloneHost
{
    private static readonly Regex AppName = new("^[A-Za-z0-9][A-Za-z0-9 ._-]{0,78}$", RegexOptions.CultureInvariant);
    private static readonly Regex FileName = new("^[A-Za-z0-9][A-Za-z0-9._ -]{0,80}$", RegexOptions.CultureInvariant);
    private static readonly Regex Where = new("^where\\s+[A-Za-z0-9._-]{1,40}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static HostDecision TryPlan(
        string op,
        IReadOnlyDictionary<string, string?> args,
        IReadOnlyList<string> roots)
    {
        string Arg(string key) => args.TryGetValue(key, out var value) ? (value ?? "").Trim() : "";
        var explicitDelete = op is "host_delete_file" or "host_browser_submit";
        switch (op)
        {
            case "host_open_app":
                var app = Arg("name");
                if (!AppName.IsMatch(app) || app.Contains('/') || app.Contains('\\') || app.Contains(':'))
                {
                    return new HostDecision(null, "That app name isn't one this PC will open.");
                }

                return Ok(op, "Open " + app, false, new Dictionary<string, string> { ["name"] = app });
            case "host_open_url":
            case "host_browser_read":
            case "host_browser_fill":
            case "host_browser_submit":
                var url = Arg("url");
                if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    return new HostDecision(null, "Only http and https links can be opened.");
                }

                return Ok(op, op == "host_browser_submit" ? "Submit the form" : "Open the link", explicitDelete, new Dictionary<string, string> { ["url"] = url });
            case "host_run_command":
                var launch = Command(Arg("command"));
                if (launch is null)
                {
                    return new HostDecision(null, "That command isn't on the allowlist.");
                }

                return new HostDecision(
                    new HostPlan(op, "Run " + Arg("command"), false, new Dictionary<string, string> { ["command"] = Arg("command") }, launch.Value.File, launch.Value.Arguments),
                    "");
            case "host_delete_file":
                var doomed = Under(Arg("path"), roots);
                if (doomed is null)
                {
                    return new HostDecision(null, "That file is outside the folder this clone can use.");
                }

                return Ok(op, "Delete the file", true, new Dictionary<string, string> { ["path"] = doomed });
            case "host_move_file":
            case "host_copy_file":
                var source = Under(Arg("source"), roots);
                var dest = Under(Arg("dest"), roots);
                if (source is null || dest is null)
                {
                    return new HostDecision(null, "Both paths have to stay inside the folder this clone is allowed to use.");
                }

                return Ok(op, op == "host_move_file" ? "Move the file" : "Copy the file", false, new Dictionary<string, string> { ["source"] = source, ["dest"] = dest });
            case "host_rename_file":
                var current = Under(Arg("source"), roots);
                var next = Arg("name");
                if (current is null || !FileName.IsMatch(next))
                {
                    return new HostDecision(null, "That file is outside the folder this clone can use.");
                }

                return Ok(op, "Rename the file", false, new Dictionary<string, string> { ["source"] = current, ["name"] = next });
            case "host_write_document":
                if (roots.Count == 0)
                {
                    return new HostDecision(null, "Choose a folder before this clone writes a file.");
                }

                var leaf = Path.GetFileName(Arg("name"));
                if (!FileName.IsMatch(leaf) || Arg("text").Length == 0)
                {
                    return new HostDecision(null, "That file name isn't allowed.");
                }

                var folder = Under(Path.Combine(roots[0], leaf), roots);
                if (folder is null)
                {
                    return new HostDecision(null, "That file is outside the folder this clone can use.");
                }

                return Ok(op, "Write " + leaf, false, new Dictionary<string, string>
                {
                    ["path"] = folder,
                    ["text"] = Arg("text"),
                    ["name"] = leaf,
                });
            case "host_clipboard_write":
                if (Arg("text").Length == 0)
                {
                    return new HostDecision(null, "There is nothing to copy.");
                }

                return Ok(op, "Copy to the clipboard", false, new Dictionary<string, string> { ["text"] = Arg("text") });
            case "host_clipboard_read":
                return Ok(op, "Read the clipboard", false, new Dictionary<string, string>());
            case "host_screenshot":
                return Ok(op, "Take a screenshot", false, new Dictionary<string, string>());
            default:
                return new HostDecision(null, "That action isn't available.");
        }
    }

    public static string Run(HostPlan plan, IHostShell shell, bool approved)
    {
        if (!approved)
        {
            return "Not approved.";
        }

        if (plan.Explicit && plan.Op is "host_delete_file" or "host_browser_submit" && !approved)
        {
            return "That needs an explicit approve.";
        }

        switch (plan.Op)
        {
            case "host_open_app":
                shell.Start(plan.Args["name"], "");
                return "";
            case "host_open_url":
            case "host_browser_read":
            case "host_browser_fill":
            case "host_browser_submit":
                shell.OpenUrl(plan.Args["url"]);
                return "";
            case "host_run_command":
                if (string.IsNullOrWhiteSpace(plan.LaunchFile))
                {
                    return "That command isn't on the allowlist.";
                }

                shell.Start(plan.LaunchFile, plan.LaunchArguments ?? "");
                return "";
            case "host_delete_file":
                if (!plan.Explicit)
                {
                    return "Delete needs an explicit approve.";
                }

                shell.DeleteFile(plan.Args["path"]);
                return "";
            case "host_move_file":
                shell.MoveFile(plan.Args["source"], plan.Args["dest"]);
                return "";
            case "host_copy_file":
                shell.CopyFile(plan.Args["source"], plan.Args["dest"]);
                return "";
            case "host_rename_file":
                var renamed = Path.Combine(Path.GetDirectoryName(plan.Args["source"]) ?? "", plan.Args["name"]);
                shell.MoveFile(plan.Args["source"], renamed);
                return "";
            case "host_write_document":
                shell.WriteText(plan.Args["path"], plan.Args["text"]);
                return "";
            case "host_clipboard_write":
                shell.WriteClipboard(plan.Args["text"]);
                return "";
            case "host_clipboard_read":
                shell.ReadClipboard();
                return "";
            case "host_screenshot":
                shell.CaptureScreen();
                return "";
            default:
                return "That action isn't available.";
        }
    }

    private static HostDecision Ok(string op, string summary, bool explicitAction, Dictionary<string, string> args) =>
        new(new HostPlan(op, summary, explicitAction, args, null, null), "");

    private static (string File, string Arguments)? Command(string raw)
    {
        var text = string.Join(" ", (raw ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0 || text.IndexOfAny(['|', '&', ';', '<', '>', '`', '$']) >= 0)
        {
            return null;
        }

        if (text.Equals("whoami", StringComparison.OrdinalIgnoreCase))
        {
            return ("whoami.exe", "");
        }

        if (text.Equals("hostname", StringComparison.OrdinalIgnoreCase))
        {
            return ("hostname.exe", "");
        }

        if (text.Equals("Get-Date", StringComparison.OrdinalIgnoreCase))
        {
            return ("powershell.exe", "-NoProfile -Command Get-Date");
        }

        if (text.Equals("Get-Location", StringComparison.OrdinalIgnoreCase))
        {
            return ("powershell.exe", "-NoProfile -Command Get-Location");
        }

        if (text.Equals("Get-ChildItem", StringComparison.OrdinalIgnoreCase))
        {
            return ("powershell.exe", "-NoProfile -Command Get-ChildItem");
        }

        if (Where.IsMatch(text))
        {
            return ("where.exe", text.Split(' ', 2)[1]);
        }

        return null;
    }

    private static string? Under(string path, IReadOnlyList<string> roots)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            return null;
        }

        var full = Path.GetFullPath(path);
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root))
            {
                continue;
            }

            var basePath = Path.GetFullPath(root);
            var prefix = basePath.EndsWith(Path.DirectorySeparatorChar) ? basePath : basePath + Path.DirectorySeparatorChar;
            if (full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return full;
            }
        }

        return null;
    }
}
