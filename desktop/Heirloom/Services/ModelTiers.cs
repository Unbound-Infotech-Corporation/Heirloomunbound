using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Heirloom.Services;

public sealed record HardwareEstimate(int RamGb, int VramGb, bool Dedicated, string Detail);

public sealed record ModelTier(
    string Id,
    string Label,
    string DailyModel,
    IReadOnlyList<string> Models,
    string? EscalateModel,
    int MinRamGb,
    int MinVramGb,
    string Summary);

/// <summary>
/// Hardware-aware talking-mind tiers for Heirloom Unbound.
/// Standard is the non-negotiable quality floor. Weak 1B–3B tags are never the default.
/// </summary>
public static class ModelTiers
{
    public const string FloorId = "standard";
    public const string StandardDaily = "qwen3.5:9b";
    public const string StandardAlt = "qwen3:14b";
    public const string ProDaily = "qwen4:35b-a3b";
    public const string ProHeavy = "qwen3.5:122b-a10b";
    public const string ProHeavyAlt = "qwen3.8-flash-next:125b-a6b-q4_K_M";
    public const string StudioDaily = "qwen3.5:122b-a10b";
    public const string StudioAlt = "qwen3.8-flash-next";
    public const string DedicatedDaily = "qwen3.5:397b-a17b";
    public const string DedicatedAlt = "deepseek-v4-flash";

    public static IReadOnlyList<ModelTier> All { get; } =
    [
        new(
            "standard",
            "Standard",
            StandardDaily,
            [StandardDaily, StandardAlt],
            null,
            16,
            8,
            "Quality floor. qwen3.5:9b or qwen3:14b on an 8–12 GB GPU or 16 GB RAM. Never a 1B–3B default."),
        new(
            "pro",
            "Pro",
            ProDaily,
            [ProDaily, ProHeavy, ProHeavyAlt],
            ProHeavy,
            32,
            24,
            "qwen4:35b-a3b daily driver. Escalate to qwen3.5:122b-a10b or qwen3.8-flash-next on high-memory rigs."),
        new(
            "studio",
            "Studio",
            StudioDaily,
            [StudioDaily, StudioAlt, ProHeavyAlt],
            StudioAlt,
            100,
            48,
            "100 GB+ class. qwen3.5:122b-a10b or qwen3.8-flash-next."),
        new(
            "dedicated",
            "Dedicated PC / Twin Box",
            DedicatedDaily,
            [DedicatedDaily, DedicatedAlt],
            DedicatedAlt,
            128,
            80,
            "Twin Box class. qwen3.5:397b-a17b or deepseek-v4-flash."),
    ];

    public static ModelTier Floor => Resolve(FloorId);

    public static ModelTier Resolve(string? id)
    {
        var key = string.IsNullOrWhiteSpace(id) ? FloorId : id.Trim();
        return All.FirstOrDefault(t => t.Id.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? Floor;
    }

    public static HardwareEstimate Estimate(int ramGb, int vramGb, bool dedicated = false, string detail = "")
    {
        var ram = Math.Max(0, ramGb);
        var vram = Math.Max(0, vramGb);
        var line = string.IsNullOrWhiteSpace(detail)
            ? $"{ram} GB RAM, {vram} GB GPU"
            : detail;
        return new HardwareEstimate(ram, vram, dedicated, line);
    }

    private static readonly object CacheGate = new();
    private static int? _cachedVramGb;
    private static int _zeroVramMisses;
    private static Task<int>? _inFlightProbe;
    private static int _probeWaiters;

    internal static Func<int>? VramReaderForTests { get; set; }

    internal static int ProbeWaitersForTests
    {
        get
        {
            lock (CacheGate)
            {
                return _probeWaiters;
            }
        }
    }

    public static bool HasCachedHardware
    {
        get
        {
            lock (CacheGate)
            {
                return _cachedVramGb is not null;
            }
        }
    }

    public static HardwareEstimate EstimateLocal(bool dedicated = false, bool probeGpu = true)
    {
        var ram = ReadRamGb();
        int vram;
        if (!probeGpu)
        {
            vram = CachedVramOrZero();
        }
        else if (TryReadCachedVram(out vram))
        {
            // Reuse a successful measurement, or a confirmed empty GPU after retry.
        }
        else
        {
            vram = WaitForProbe();
        }

        return Estimate(ram, vram, dedicated, $"{ram} GB RAM, {vram} GB GPU");
    }

    public static HardwareEstimate CachedOrEstimate(bool dedicated = false)
    {
        var ram = ReadRamGb();
        var vram = CachedVramOrZero();
        return Estimate(ram, vram, dedicated, $"{ram} GB RAM, {vram} GB GPU");
    }

    public static async Task<HardwareEstimate> EnsureLocalAsync(bool dedicated = false)
    {
        Task<int>? pending;
        lock (CacheGate)
        {
            if (_cachedVramGb is not null)
            {
                pending = null;
            }
            else
            {
                _inFlightProbe ??= Task.Run(ProbeAndRemember);
                pending = _inFlightProbe;
            }
        }

        if (pending is not null)
        {
            await pending.ConfigureAwait(false);
        }

        if (!HasCachedHardware)
        {
            await Task.Run(WaitForProbe).ConfigureAwait(false);
        }

        return CachedOrEstimate(dedicated);
    }

    internal static void ResetCacheForTests()
    {
        lock (CacheGate)
        {
            _cachedVramGb = null;
            _zeroVramMisses = 0;
            _inFlightProbe = null;
            _probeWaiters = 0;
        }

        VramReaderForTests = null;
    }

    private static int CachedVramOrZero()
    {
        lock (CacheGate)
        {
            return _cachedVramGb ?? 0;
        }
    }

    private static bool TryReadCachedVram(out int vram)
    {
        lock (CacheGate)
        {
            if (_cachedVramGb is { } cached)
            {
                vram = cached;
                return true;
            }
        }

        vram = 0;
        return false;
    }

    private static int WaitForProbe()
    {
        Task<int> pending;
        lock (CacheGate)
        {
            if (_cachedVramGb is { } cached)
            {
                return cached;
            }

            _inFlightProbe ??= Task.Run(ProbeAndRemember);
            pending = _inFlightProbe;
            _probeWaiters++;
        }

        try
        {
            return pending.GetAwaiter().GetResult();
        }
        finally
        {
            lock (CacheGate)
            {
                _probeWaiters--;
            }
        }
    }

    private static int ProbeAndRemember()
    {
        try
        {
            var measured = ReadVramGb();
            lock (CacheGate)
            {
                if (measured > 0)
                {
                    _cachedVramGb = measured;
                    _zeroVramMisses = 0;
                }
                else if (_cachedVramGb is > 0)
                {
                    measured = _cachedVramGb.Value;
                }
                else
                {
                    _zeroVramMisses++;
                    if (_zeroVramMisses >= 2)
                    {
                        _cachedVramGb = 0;
                    }
                }

                return _cachedVramGb ?? measured;
            }
        }
        finally
        {
            lock (CacheGate)
            {
                _inFlightProbe = null;
            }
        }
    }

    public static string WantedDailyModel(string? selectedTier, HardwareEstimate hardware)
    {
        if (!string.IsNullOrWhiteSpace(selectedTier))
        {
            return Resolve(selectedTier).DailyModel;
        }

        return Recommend(hardware).DailyModel;
    }

    public static string? PickInstalled(IEnumerable<string> models, string? selectedTier)
    {
        var list = models.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).ToList();
        if (list.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(selectedTier))
        {
            foreach (var tag in Resolve(selectedTier).Models)
            {
                var hit = list.FirstOrDefault(m => m.Contains(tag, StringComparison.OrdinalIgnoreCase));
                if (hit is not null)
                {
                    return hit;
                }
            }
        }

        return null;
    }

    public static bool DedicatedHardwareFits(int ramGb, int vramGb) =>
        ramGb >= Resolve("dedicated").MinRamGb || vramGb >= Resolve("dedicated").MinVramGb;

    public static bool WantsDedicatedTier(string? machineRole, bool dedicatedConsent) =>
        dedicatedConsent
        && string.Equals(machineRole, "dedicated", StringComparison.OrdinalIgnoreCase);

    public static ModelTier Recommend(HardwareEstimate hardware)
    {
        if ((hardware.Dedicated && DedicatedHardwareFits(hardware.RamGb, hardware.VramGb))
            || hardware.VramGb >= 80
            || hardware.RamGb >= 128)
        {
            return Resolve("dedicated");
        }

        if (hardware.RamGb >= 100 || hardware.VramGb >= 48)
        {
            return Resolve("studio");
        }

        if (hardware.VramGb >= 24 || hardware.RamGb >= 32)
        {
            return Resolve("pro");
        }

        return Floor;
    }

    public static string DailyModel(HardwareEstimate hardware, bool escalate = false)
    {
        var tier = Recommend(hardware);
        if (escalate && !string.IsNullOrWhiteSpace(tier.EscalateModel) && CanEscalate(hardware, tier))
        {
            return tier.EscalateModel!;
        }

        return tier.DailyModel;
    }

    public static bool CanEscalate(HardwareEstimate hardware, ModelTier? tier = null)
    {
        var chosen = tier ?? Recommend(hardware);
        return chosen.Id switch
        {
            "pro" => hardware.VramGb >= 32 && hardware.RamGb >= 64,
            "studio" => hardware.RamGb >= 100 || hardware.VramGb >= 48,
            "dedicated" => true,
            _ => false,
        };
    }

    public static bool IsBelowFloor(string? modelTag)
    {
        var n = (modelTag ?? "").Trim().ToLowerInvariant();
        if (n.Length == 0)
        {
            return true;
        }

        if (n.Contains("tinyllama", StringComparison.Ordinal)
            || n.Contains("phi3:mini", StringComparison.Ordinal)
            || n.Contains("gemma:2b", StringComparison.Ordinal))
        {
            return true;
        }

        return System.Text.RegularExpressions.Regex.IsMatch(n, @"(^|[:\-_])([1-3](\.\d+)?)b\b");
    }

    public static bool MeetsFloor(string? modelTag) => !IsBelowFloor(modelTag);

    public static string TwinGuide(HardwareEstimate hardware)
    {
        var tier = Recommend(hardware);
        var below = hardware.RamGb < Floor.MinRamGb && hardware.VramGb < Floor.MinVramGb;
        var floorNote = below
            ? " This computer is under the Standard floor, so I will still aim for Standard quality and say so plainly."
            : "";
        var escalate = CanEscalate(hardware, tier)
            ? $" When a question needs deeper thinking I can escalate to {tier.EscalateModel}."
            : "";
        return $"This computer looks like {hardware.Detail}. I recommend {tier.Label}: {tier.DailyModel}.{escalate}{floorNote} Standard is the minimum quality for your Twin.";
    }

    public static IReadOnlyDictionary<string, object> PublicCatalog(HardwareEstimate? hardware = null)
    {
        var hw = hardware ?? Estimate(16, 8);
        var recommended = Recommend(hw);
        return new Dictionary<string, object>
        {
            ["floor"] = FloorId,
            ["recommended"] = recommended.Id,
            ["guide"] = TwinGuide(hw),
            ["hardware"] = new Dictionary<string, object>
            {
                ["ram_gb"] = hw.RamGb,
                ["vram_gb"] = hw.VramGb,
                ["dedicated"] = hw.Dedicated,
                ["detail"] = hw.Detail,
            },
            ["tiers"] = All.Select(t => new Dictionary<string, object?>
            {
                ["id"] = t.Id,
                ["label"] = t.Label,
                ["daily_model"] = t.DailyModel,
                ["models"] = t.Models,
                ["escalate_model"] = t.EscalateModel,
                ["min_ram_gb"] = t.MinRamGb,
                ["min_vram_gb"] = t.MinVramGb,
                ["summary"] = t.Summary,
            }).ToList(),
        };
    }

    private static int ReadRamGb()
    {
        try
        {
            var bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (bytes <= 0)
            {
                return 16;
            }

            return Math.Max(1, (int)Math.Round(bytes / (1024d * 1024d * 1024d)));
        }
        catch
        {
            return 16;
        }
    }

    private static int ReadVramGb()
    {
        if (VramReaderForTests is { } reader)
        {
            return Math.Max(0, reader());
        }

        var nvidia = ReadNvidiaVramGb();
        if (nvidia > 0)
        {
            return nvidia;
        }

        var amd = ReadAmdVramGb();
        if (amd > 0)
        {
            return amd;
        }

        return ReadWindowsAdapterVramGb();
    }

    private static int ReadNvidiaVramGb()
    {
        var exe = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "nvidia-smi.exe" : "nvidia-smi";
        var output = RunProbe(exe, "--query-gpu=memory.total --format=csv,noheader,nounits");
        return ParseMibToGb(output);
    }

    private static int ReadAmdVramGb()
    {
        var output = RunProbe("rocm-smi", "--showmeminfo vram --csv");
        if (string.IsNullOrWhiteSpace(output))
        {
            return 0;
        }

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Contains("vram", StringComparison.OrdinalIgnoreCase) && line.Any(char.IsDigit))
            {
                var gb = ParseBytesOrMibToGb(line);
                if (gb > 0)
                {
                    return gb;
                }
            }
        }

        return ParseMibToGb(output);
    }

    private static int ReadWindowsAdapterVramGb()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return 0;
        }

        try
        {
            var best = 0L;
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (root is null)
            {
                return 0;
            }

            foreach (var name in root.GetSubKeyNames())
            {
                using var adapter = root.OpenSubKey(name);
                var raw = adapter?.GetValue("HardwareInformation.qwMemorySize");
                var bytes = raw switch
                {
                    long l => l,
                    int i => i,
                    byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
                    _ => 0L,
                };
                if (bytes > best)
                {
                    best = bytes;
                }
            }

            return best <= 0 ? 0 : Math.Max(1, (int)Math.Round(best / (1024d * 1024d * 1024d)));
        }
        catch
        {
            return 0;
        }
    }

    private static string? RunProbe(string exe, string args)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (proc is null)
            {
                return null;
            }

            if (!proc.WaitForExit(2000))
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best-effort stop so a hung driver query cannot freeze launch.
                }

                return null;
            }

            return proc.StandardOutput.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }

    private static int ParseMibToGb(string? output)
    {
        var first = (output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (first is null)
        {
            return 0;
        }

        var digits = new string(first.Where(c => char.IsDigit(c) || c == '.').ToArray());
        if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var mib) || mib <= 0)
        {
            return 0;
        }

        return Math.Max(1, (int)Math.Round(mib / 1024d));
    }

    private static int ParseBytesOrMibToGb(string line)
    {
        var digits = new string(line.Where(c => char.IsDigit(c) || c == '.').ToArray());
        if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value <= 0)
        {
            return 0;
        }

        if (value > 1024 * 1024)
        {
            return Math.Max(1, (int)Math.Round(value / (1024d * 1024d * 1024d)));
        }

        return Math.Max(1, (int)Math.Round(value / 1024d));
    }
}
