using Heirloom.Services;
using Xunit;

namespace Heirloom.Tests;

public class ExternalBridgeCoreTests
{
    [Fact]
    public void Grok_bot_never_leaves_without_opt_in_and_confirm()
    {
        Assert.False(ExternalBridgeCore.PlanGrokConnect(false, true).MayLeaveLocalTwin);
        Assert.False(ExternalBridgeCore.PlanGrokConnect(true, false).MayLeaveLocalTwin);
        Assert.True(ExternalBridgeCore.PlanGrokConnect(true, true).MayLeaveLocalTwin);
        Assert.False(ExternalBridgeCore.MayLeaveLocalTwin(true, false));
        Assert.False(ExternalBridgeCore.MayLeaveLocalTwin(false, true));
        Assert.True(ExternalBridgeCore.MayLeaveLocalTwin(true, true));
        Assert.Contains("free tier", ExternalBridgeCore.PlanGrokConnect(true, false).ConfirmPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Heirloom Unbound", ExternalBridgeCore.PlanGrokConnect(true, true).TwinLead);
    }

    [Fact]
    public void Grok_handoff_stays_on_this_computer()
    {
        var root = Path.Combine(Path.GetTempPath(), "heirloom-grok-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var handoff = ExternalBridgeCore.WriteGrokHandoff(root, "Plan Saturday", "I can help.");
            var brief = File.ReadAllText(handoff.BriefPath);
            Assert.Contains("Heirloom Unbound", brief);
            Assert.Contains("Plan Saturday", brief);
            Assert.Contains("grok.com", handoff.DownloadUrl);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Cursor_detect_and_handoff_stay_local()
    {
        var missing = ExternalBridgeCore.DetectCursor(["/no/such/cursor"], _ => false);
        Assert.False(missing.Installed);
        Assert.Equal(ExternalBridgeCore.CursorDownloadUrl, missing.DownloadUrl);

        var root = Path.Combine(Path.GetTempPath(), "heirloom-cursor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fake = Path.Combine(root, "cursor");
            File.WriteAllText(fake, "x");
            var found = ExternalBridgeCore.DetectCursor([fake], path => path == fake);
            Assert.True(found.Installed);
            var handoff = ExternalBridgeCore.WriteHandoff(root, "Build a notes app", "I can help.", found);
            var brief = File.ReadAllText(handoff.BriefPath);
            Assert.Contains("Heirloom Unbound", brief);
            Assert.Contains("Build a notes app", brief);
            Assert.True(handoff.CursorInstalled);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
