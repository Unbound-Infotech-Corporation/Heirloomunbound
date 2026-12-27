using Heirloom.Services;
using Xunit;

namespace Heirloom.Tests;

public class ShareScreenCoreTests
{
    [Fact]
    public void Share_screen_defaults_off_and_needs_confirm()
    {
        Assert.False(ShareScreenCore.PlanStart(false, true).MayCapture);
        Assert.False(ShareScreenCore.PlanStart(true, false).Sharing);
        Assert.True(ShareScreenCore.PlanStart(true, true).MayCapture);
        Assert.False(ShareScreenCore.MayCapture(false, true));
        Assert.True(ShareScreenCore.MayCapture(true, true));
    }

    [Fact]
    public void Indicator_shows_sharing_and_stop()
    {
        var idle = ShareScreenCore.Indicator(false);
        Assert.False(idle.Visible);
        var live = ShareScreenCore.Indicator(true);
        Assert.True(live.Visible);
        Assert.Equal("Sharing screen", live.Label);
        Assert.Equal("Stop sharing", live.StopLabel);
    }

    [Fact]
    public void Chat_first_routes_share_and_see_screen()
    {
        var share = ChatFirstCore.TryRoute("share my screen");
        var see = ChatFirstCore.TryRoute("can you see my screen");
        Assert.NotNull(share);
        Assert.Equal("share-screen", share!.CapabilityId);
        Assert.True(share.NeedsConfirm);
        Assert.NotNull(see);
        Assert.Equal(ChatFirstCore.KindShareScreen, see!.Kind);
        Assert.True(ShareScreenCore.IsStopRequest("please stop sharing"));
        Assert.True(ShareScreenCore.IsStopRequest("can you stop sharing"));
        Assert.Equal("qwen2.5vl:7b", ShareScreenCore.PickVisionModel(["llava:7b", "qwen2.5vl:7b"]));
        Assert.Equal("qwen2.5vl:3b", ShareScreenCore.PickVisionModel(["qwen2.5vl:3b"]));
        Assert.True(ShareScreenCore.IsStopRequest("stop sharing please"));
        Assert.False(ShareScreenCore.IsStopRequest("don't stop sharing"));
        Assert.False(ShareScreenCore.IsStopRequest("dont stop sharing"));
        Assert.False(ShareScreenCore.IsStopRequest("please don’t stop sharing"));
        Assert.False(ShareScreenCore.IsStopRequest("can you not stop sharing"));
        Assert.False(ShareScreenCore.IsStopRequest("please don't you stop sharing"));
        Assert.False(ShareScreenCore.IsStopRequest("hey, why did you stop sharing"));
        Assert.False(ShareScreenCore.IsStopRequest("can you see if we should stop sharing"));
        Assert.False(ShareScreenCore.IsStopRequest("I had to stop sharing the farm please"));
        Assert.False(ShareScreenCore.IsNegatedStop("whenever I stop sharing"));
        Assert.Null(ChatFirstCore.TryRoute("dont stop sharing"));
        Assert.Equal("share-screen", ChatFirstCore.TryRoute("dont stop sharing and look at my screen")!.CapabilityId);
        Assert.Equal("share-screen", ChatFirstCore.TryRoute("whenever I stop sharing, look at my screen")!.CapabilityId);
        Assert.Null(ChatFirstCore.TryRoute("hey, why did you stop sharing"));
        Assert.Null(ChatFirstCore.TryRoute("can you see if we should stop sharing"));
        Assert.Equal("settings", ChatFirstCore.TryRoute("dont stop sharing and open settings")!.DocumentId);
        Assert.Equal("avatar", ChatFirstCore.TryRoute("dont stop sharing and clone my voice")!.DocumentId);
        Assert.Equal("archive", ChatFirstCore.TryRoute("dont stop sharing and record a memory")!.DocumentId);
        Assert.Equal("letters", ChatFirstCore.TryRoute("dont stop sharing and write a letter")!.DocumentId);
        var stop = ChatFirstCore.TryRoute("please stop sharing");
        Assert.NotNull(stop);
        Assert.False(stop!.NeedsConfirm);
    }

    [Fact]
    public void Captures_stay_local_unless_an_external_send_is_confirmed()
    {
        Assert.False(ShareScreenCore.MaySendCaptureExternally(true, false));
        Assert.True(ShareScreenCore.MaySendCaptureExternally(true, true));
        var prompt = ShareScreenCore.LocalVisionPrompt("what is this error?", "A settings window is open.");
        Assert.Contains("settings window", prompt);
        Assert.Contains("local", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("qwen2.5vl:7b", ShareScreenCore.PickVisionModel(["qwen2.5:14b"]));
        Assert.Equal("qwen2.5vl:7b", ShareScreenCore.PickVisionModel(["qwen2.5vl:7b", "qwen2.5:14b"]));
    }
}
