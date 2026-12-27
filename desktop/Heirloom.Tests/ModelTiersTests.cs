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
        Assert.Equal("qwen4:35b-a3b", ModelTiers.Recommend(ModelTiers.Estimate(32, 24, dedicated: true)).DailyModel);
        Assert.Equal("pro", ModelTiers.Recommend(ModelTiers.Estimate(64, 32, dedicated: true)).Id);
        Assert.Equal("dedicated", ModelTiers.Recommend(ModelTiers.Estimate(128, 80, dedicated: true)).Id);
        Assert.False(ModelTiers.WantsDedicatedTier("dedicated", dedicatedConsent: false));
        Assert.True(ModelTiers.WantsDedicatedTier("dedicated", dedicatedConsent: true));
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
    public void Cached_vram_survives_a_machine_role_change()
    {
        ModelTiers.ResetCacheForTests();
        ModelTiers.VramReaderForTests = () => 24;
        try
        {
            var probed = ModelTiers.EstimateLocal(dedicated: true);
            Assert.Equal(24, probed.VramGb);
            Assert.True(probed.Dedicated);

            var daily = ModelTiers.CachedOrEstimate(dedicated: false);
            Assert.Equal(24, daily.VramGb);
            Assert.False(daily.Dedicated);
            Assert.Equal("pro", ModelTiers.Recommend(daily).Id);
        }
        finally
        {
            ModelTiers.ResetCacheForTests();
        }
    }

    [Fact]
    public void Failed_gpu_probe_is_not_frozen_for_the_session()
    {
        ModelTiers.ResetCacheForTests();
        var reads = 0;
        ModelTiers.VramReaderForTests = () =>
        {
            reads++;
            return reads == 1 ? 0 : 32;
        };
        try
        {
            var first = ModelTiers.EstimateLocal();
            Assert.Equal(0, first.VramGb);
            Assert.False(ModelTiers.HasCachedHardware);

            var cached = ModelTiers.CachedOrEstimate();
            Assert.Equal(0, cached.VramGb);

            var retry = ModelTiers.EstimateLocal();
            Assert.Equal(32, retry.VramGb);
            Assert.True(ModelTiers.HasCachedHardware);
            Assert.Equal(32, ModelTiers.CachedOrEstimate().VramGb);
        }
        finally
        {
            ModelTiers.ResetCacheForTests();
        }
    }

    [Fact]
    public async Task Concurrent_failed_probes_count_as_one_miss()
    {
        ModelTiers.ResetCacheForTests();
        var reads = 0;
        using var started = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        ModelTiers.VramReaderForTests = () =>
        {
            Interlocked.Increment(ref reads);
            started.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return 0;
        };
        try
        {
            var first = Task.Run(() => ModelTiers.EstimateLocal());
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            var second = Task.Run(() => ModelTiers.EstimateLocal());
            Assert.True(WaitForProbeWaiters(2, TimeSpan.FromSeconds(5)));
            var third = ModelTiers.EnsureLocalAsync();
            release.Set();
            await Task.WhenAll(first, second, third);

            Assert.Equal(2, reads);
            Assert.True(ModelTiers.HasCachedHardware);
            Assert.Equal(0, ModelTiers.CachedOrEstimate().VramGb);
        }
        finally
        {
            release.Set();
            ModelTiers.ResetCacheForTests();
        }
    }

    [Fact]
    public async Task Overlapping_startup_failure_does_not_freeze_vram()
    {
        ModelTiers.ResetCacheForTests();
        var reads = 0;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        ModelTiers.VramReaderForTests = () =>
        {
            var n = Interlocked.Increment(ref reads);
            if (n == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return 0;
            }

            return 24;
        };
        try
        {
            var first = Task.Run(() => ModelTiers.EstimateLocal());
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            var overlap = Task.Run(() => ModelTiers.EstimateLocal());
            Assert.True(WaitForProbeWaiters(2, TimeSpan.FromSeconds(5)));
            release.Set();
            await Task.WhenAll(first, overlap);

            Assert.Equal(1, reads);
            Assert.False(ModelTiers.HasCachedHardware);

            var retry = ModelTiers.EstimateLocal();
            Assert.Equal(24, retry.VramGb);
            Assert.Equal("pro", ModelTiers.Recommend(retry).Id);
        }
        finally
        {
            release.Set();
            ModelTiers.ResetCacheForTests();
        }
    }

    private static bool WaitForProbeWaiters(int expected, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (ModelTiers.ProbeWaitersForTests >= expected)
            {
                return true;
            }

            Thread.Sleep(5);
        }

        return ModelTiers.ProbeWaitersForTests >= expected;
    }

    [Fact]
    public async Task Ensure_local_waits_for_the_gpu_probe()
    {
        ModelTiers.ResetCacheForTests();
        ModelTiers.VramReaderForTests = () => 24;
        try
        {
            Assert.Equal(0, ModelTiers.CachedOrEstimate().VramGb);
            var hardware = await ModelTiers.EnsureLocalAsync();
            Assert.Equal(24, hardware.VramGb);
            Assert.Equal("pro", ModelTiers.Recommend(hardware).Id);
        }
        finally
        {
            ModelTiers.ResetCacheForTests();
        }
    }

    [Fact]
    public void Selected_tier_picks_the_installed_daily_model()
    {
        Assert.Equal("qwen4:35b-a3b", ModelTiers.PickInstalled(["qwen3.5:9b", "qwen4:35b-a3b"], "pro"));
        Assert.Equal("qwen3.5:122b-a10b", ModelTiers.WantedDailyModel("studio", ModelTiers.Estimate(16, 8)));
        Assert.Equal("qwen4:35b-a3b", ModelTiers.WantedDailyModel("", ModelTiers.Estimate(32, 24)));
        Assert.Equal("qwen3.5:9b", ModelTiers.WantedDailyModel("", ModelTiers.Estimate(16, 8)));
        Assert.Equal("qwen3.5:9b", ModelTiers.Recommend(ModelTiers.Estimate(16, 8, dedicated: true)).DailyModel);
        Assert.Equal("pro", ModelTiers.Recommend(ModelTiers.Estimate(64, 32)).Id);
    }
}
