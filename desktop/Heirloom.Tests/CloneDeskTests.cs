using Heirloom.BoxCore;
using Xunit;

namespace Heirloom.Tests;

public class CloneDeskTests
{
    [Fact]
    public void Microphone_toggle_holds_and_push_to_talk_sends()
    {
        Assert.False(CloneMic.Capture(toggleLatched: false, held: false));
        Assert.True(CloneMic.Capture(toggleLatched: true, held: false));
        Assert.True(CloneMic.Capture(toggleLatched: false, held: true));
        Assert.True(CloneMic.SendOnRelease(releasedFromHold: true, toggleLatched: false));
        Assert.False(CloneMic.SendOnRelease(releasedFromHold: true, toggleLatched: true));
        Assert.False(CloneMic.SendOnRelease(releasedFromHold: false, toggleLatched: false));
    }

    [Fact]
    public void Default_icon_is_the_gilded_bust()
    {
        Assert.Equal("gilded-bust", CloneIcons.DefaultId);
        Assert.Equal("gilded-bust", CloneIcons.Normalize(null));
        Assert.Equal("bronze-mask", CloneIcons.Normalize("bronze-mask"));
        Assert.Equal("gilded-bust", CloneIcons.Normalize("upload:nope"));
        Assert.Equal("twin-echo", CloneIcons.Normalize("twin-echo"));
        Assert.False(CloneChrome.ShowDelete(isDefault: true));
        Assert.True(CloneChrome.ShowDelete(isDefault: false));
    }

    [Fact]
    public void Roster_parse_keeps_the_default_twin()
    {
        const string json = """
            {"clones":[
              {"clone_id":"cln_twin","name":"Twin","icon":"gilded-bust","is_default":true,"documents_folder":"C:\\\\Vault"},
              {"clone_id":"cln_mira","name":"Mira","icon":"bronze-mask","enabled":false}
            ]}
            """;
        var items = CloneRoster.Parse(json);
        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsDefault);
        Assert.Equal("Twin", items[0].Name);
        Assert.False(items[1].Enabled);
    }

    [Fact]
    public void Turn_parse_shows_activity_and_an_approval_card()
    {
        const string json = """
            {"reply":"That needs your approval before I do it.",
             "activity":[{"tool":"search_files","label":"Searching files..."}],
             "approvals":[{"approval_id":"apr_1","label":"Drafting an email","reason":"Nothing is sent.","explicit":false,"status":"pending"}]}
            """;
        var turn = CloneTurn.Parse(json);
        Assert.Equal("Searching files...", turn.Activity[0]);
        Assert.Equal("apr_1", turn.Approvals[0].Id);
        Assert.Equal("pending", turn.Approvals[0].Status);
    }

    [Fact]
    public void Host_allows_whoami_and_refuses_a_shell()
    {
        var ok = CloneHost.TryPlan("host_run_command", new Dictionary<string, string?> { ["command"] = "whoami" }, []);
        Assert.NotNull(ok.Plan);
        Assert.Equal("whoami.exe", ok.Plan!.LaunchFile);
        var shell = new FakeShell();
        Assert.Equal("Not approved.", CloneHost.Run(ok.Plan, shell, approved: false));
        Assert.Empty(shell.Starts);
        Assert.Equal("", CloneHost.Run(ok.Plan, shell, approved: true));
        Assert.Equal("whoami.exe", shell.Starts[0].File);

        var blocked = CloneHost.TryPlan("host_run_command", new Dictionary<string, string?> { ["command"] = "whoami && del" }, []);
        Assert.Null(blocked.Plan);
        Assert.Contains("allowlist", blocked.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Delete_stays_inside_the_folder_and_needs_approve()
    {
        var root = Path.Combine(Path.GetTempPath(), "heirloom-clone-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "taxes.pdf");
            var plan = CloneHost.TryPlan("host_delete_file", new Dictionary<string, string?> { ["path"] = file }, [root]);
            Assert.NotNull(plan.Plan);
            Assert.True(plan.Plan!.Explicit);
            var outside = Path.Combine(Path.GetTempPath(), "not-this-clone", "x.txt");
            var refused = CloneHost.TryPlan("host_delete_file", new Dictionary<string, string?> { ["path"] = outside }, [root]);
            Assert.Null(refused.Plan);
            var shell = new FakeShell();
            Assert.Equal("", CloneHost.Run(plan.Plan, shell, approved: true));
            Assert.Contains(shell.Deletes, path => path.EndsWith("taxes.pdf", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Document_name_cannot_leave_the_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "heirloom-clone-docs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var missing = CloneHost.TryPlan(
                "host_write_document",
                new Dictionary<string, string?> { ["name"] = "note.md", ["text"] = "hello" },
                []);
            Assert.Null(missing.Plan);
            var plan = CloneHost.TryPlan(
                "host_write_document",
                new Dictionary<string, string?> { ["name"] = "../secret.md", ["text"] = "hello" },
                [root]);
            Assert.NotNull(plan.Plan);
            Assert.StartsWith(Path.GetFullPath(root), plan.Plan!.Args["path"], StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith("secret.md", plan.Plan.Args["path"], StringComparison.OrdinalIgnoreCase);
            var shell = new FakeShell();
            Assert.Equal("", CloneHost.Run(plan.Plan, shell, approved: true));
            Assert.Single(shell.Writes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakeShell : IHostShell
    {
        public List<(string File, string Arguments)> Starts { get; } = [];

        public List<string> Deletes { get; } = [];

        public List<(string Path, string Text)> Writes { get; } = [];

        public void Start(string file, string arguments) => Starts.Add((file, arguments));

        public void OpenUrl(string url) => Starts.Add((url, ""));

        public void WriteText(string path, string text) => Writes.Add((path, text));

        public void CopyFile(string source, string dest)
        {
        }

        public void MoveFile(string source, string dest)
        {
        }

        public void DeleteFile(string path) => Deletes.Add(path);

        public void WriteClipboard(string text)
        {
        }

        public string ReadClipboard() => "";

        public byte[] CaptureScreen() => [];
    }
}
