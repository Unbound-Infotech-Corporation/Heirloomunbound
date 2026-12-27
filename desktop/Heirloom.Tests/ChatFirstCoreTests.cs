using Heirloom.Services;
using Xunit;

namespace Heirloom.Tests;

public class ChatFirstCoreTests
{
    [Fact]
    public void Menu_and_language_share_the_voice_flow()
    {
        var menu = ChatFirstCore.FromMenu("voice");
        var language = ChatFirstCore.TryRoute("help me clone my voice");
        Assert.NotNull(language);
        Assert.True(ChatFirstCore.SameFlow(menu, language!));
        Assert.Equal("avatar", language!.DocumentId);
        Assert.Contains("clone your voice", language.TwinLead, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Record_a_memory_routes_to_the_vault()
    {
        var route = ChatFirstCore.TryRoute("record a memory");
        Assert.NotNull(route);
        Assert.Equal("vault", route!.CapabilityId);
        Assert.Equal("archive", route.DocumentId);
        Assert.False(VideoIntent.TryParse("record a memory", out _));
    }

    [Fact]
    public void Enter_sends_and_shift_enter_keeps_a_newline()
    {
        Assert.True(ChatFirstCore.EnterSends(enterPressed: true, shiftHeld: false));
        Assert.False(ChatFirstCore.EnterSends(enterPressed: true, shiftHeld: true));
        Assert.False(ChatFirstCore.EnterSends(enterPressed: false, shiftHeld: false));
    }

    [Fact]
    public void Open_settings_is_a_file_menu_flow()
    {
        var route = ChatFirstCore.TryRoute("open settings");
        Assert.NotNull(route);
        Assert.Equal(ChatFirstCore.KindSettings, route!.Kind);
        Assert.Equal("settings", route.DocumentId);
    }

    [Fact]
    public void Groups_keep_the_five_capability_families()
    {
        Assert.Equal(5, ChatFirstCore.Groups.Count);
        Assert.Equal("Tell Your Story (Biographer)", ChatFirstCore.Groups[0].Label);
        Assert.Contains(ChatFirstCore.AllItems, item => item.Id == "grok-bot");
        Assert.Contains(ChatFirstCore.AllItems, item => item.Id == "cursor");
        Assert.Contains(ChatFirstCore.AllItems, item => item.Id == "byo-ai");
        Assert.Contains(ChatFirstCore.AllItems, item => item.Id == "share-screen");
        Assert.Contains(ChatFirstCore.AllItems, item => item.Label == "Ask another AI");
        Assert.DoesNotContain(ChatFirstCore.AllItems, item => item.Label.Contains("BYO", StringComparison.Ordinal));
    }

    [Fact]
    public void Unrelated_sitting_talk_does_not_route()
    {
        Assert.Null(ChatFirstCore.TryRoute("what was the farm like in Vermont?"));
        Assert.Null(ChatFirstCore.TryRoute("I need to back up the truck before supper."));
        Assert.Null(ChatFirstCore.TryRoute("My father was a power user of the old radio."));
        Assert.Null(ChatFirstCore.TryRoute("She wrote letters for my heirs every Christmas."));
        Assert.Null(ChatFirstCore.TryRoute("Which model of tractor did we keep in the barn?"));
    }
}
