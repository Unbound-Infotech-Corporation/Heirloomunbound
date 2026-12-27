using Heirloom.Services;
using Xunit;

namespace Heirloom.Tests;

public class ModelTiersTests
{
    [Fact]
    public void Standard_is_the_floor_and_tiny_tags_fail_it()
    {
        Assert.Equal("standard", ModelTiers.FloorId);
        Assert.Equal("standard", ModelTiers.Recommend(ModelTiers.Estimate(8, 4)).Id);
        Assert.Equal("qwen3.5:9b", ModelTiers.Recommend(ModelTiers.Estimate(16, 8)).DailyModel);
        Assert.Contains("qwen3:14b", ModelTiers.Floor.Models);
        Assert.True(ModelTiers.IsBelowFloor("llama3.2:1b"));
        Assert.True(ModelTiers.IsBelowFloor("qwen2.5:3b"));
        Assert.False(ModelTiers.IsBelowFloor("qwen3.5:9b"));
        Assert.Equal("qwen3.5:9b", SetupCopy.TwinMindName);
    }

    [Fact]
    public void Pro_studio_and_dedicated_scale_with_hardware()
    {
        Assert.Equal("pro", ModelTiers.Recommend(ModelTiers.Estimate(32, 24)).Id);
        Assert.Equal("qwen4:35b-a3b", ModelTiers.Recommend(ModelTiers.Estimate(32, 24)).DailyModel);
        Assert.Equal("qwen3.5:122b-a10b", ModelTiers.DailyModel(ModelTiers.Estimate(64, 32), escalate: true));
        Assert.Equal("studio", ModelTiers.Recommend(ModelTiers.Estimate(100, 24)).Id);
        Assert.Equal("dedicated", ModelTiers.Recommend(ModelTiers.Estimate(128, 80)).Id);
        Assert.Equal("qwen3.5:397b-a17b", ModelTiers.Recommend(ModelTiers.Estimate(32, 24, dedicated: true)).DailyModel);
        Assert.Contains("deepseek-v4-flash", ModelTiers.Resolve("dedicated").Models);
    }

    [Fact]
    public void Twin_guide_names_the_standard_floor()
    {
        var guide = ModelTiers.TwinGuide(ModelTiers.Estimate(16, 8));
        Assert.Contains("Standard", guide);
        Assert.Contains("qwen3.5:9b", guide);
    }

    [Fact]
    public void Picker_skips_below_floor_when_a_standard_mind_is_present()
    {
        var picked = ModelPicker.PickGenerate(["qwen2.5:3b", "qwen3.5:9b", "llava:7b"]);
        Assert.Equal("qwen3.5:9b", picked);
    }

    [Fact]
    public void Selected_tier_picks_the_installed_daily_model()
    {
        Assert.Equal("qwen4:35b-a3b", ModelTiers.PickInstalled(["qwen3.5:9b", "qwen4:35b-a3b"], "pro"));
        Assert.Equal("qwen3.5:122b-a10b", ModelTiers.WantedDailyModel("studio", ModelTiers.Estimate(16, 8)));
        Assert.Equal("qwen4:35b-a3b", ModelTiers.WantedDailyModel("", ModelTiers.Estimate(32, 24)));
        Assert.Equal("qwen3.5:9b", ModelTiers.WantedDailyModel("", ModelTiers.Estimate(16, 8)));
        Assert.Equal("qwen3.5:397b-a17b", ModelTiers.Recommend(ModelTiers.Estimate(16, 8, dedicated: true)).DailyModel);
    }
}
