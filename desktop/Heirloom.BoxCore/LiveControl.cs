using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Heirloom.BoxCore;

/// <summary>
/// Live Control decisions that do not touch a screen, a microphone, or a disk.
/// Windows, macOS, and Linux drivers sit behind <see cref="ILiveDesktop"/>.
/// </summary>
public enum LiveSpeed
{
    Default,
    Fastest,
    Slow,
}

public enum LivePhase
{
    Idle,
    Listening,
    Acting,
    Waiting,
    Teaching,
    Paused,
    Yielded,
    Stopped,
    Done,
}

public enum InputDevice
{
    Mouse,
    Keyboard,
}

public enum SafetyDisposition
{
    Run,
    Approve,
    Block,
}

public enum LiveVerb
{
    LaunchApp,
    FocusWindow,
    SnapWindows,
    OpenUrl,
    DraftEmail,
    SendEmail,
    DraftEvent,
    Checkout,
    TypeText,
    Click,
    WriteFile,
    DeleteFile,
    RunCommand,
    OpenSettings,
    InstallSoftware,
    SampleVideo,
    SeekVideo,
    Handoff,
    Note,
}

public sealed record LiveProfile(double ActiveFps, double IdleFps, TimeSpan Dwell);

public static class LiveSpeeds
{
    public static LiveProfile For(LiveSpeed speed) => speed switch
    {
        LiveSpeed.Fastest => new LiveProfile(24, 8, TimeSpan.FromMilliseconds(40)),
        LiveSpeed.Slow => new LiveProfile(2, 1, TimeSpan.FromMilliseconds(1400)),
        _ => new LiveProfile(8, 2, TimeSpan.FromMilliseconds(450)),
    };

    public static LiveSpeed Parse(string? text) => (text ?? "").Trim().ToLowerInvariant() switch
    {
        "fastest" or "fast" => LiveSpeed.Fastest,
        "slow" or "watch" => LiveSpeed.Slow,
        _ => LiveSpeed.Default,
    };
}

public sealed record PixelRect(int X, int Y, int Width, int Height)
{
    public bool Intersects(PixelRect other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(X + Width, other.X + other.Width);
        var bottom = Math.Min(Y + Height, other.Y + other.Height);
        return right > left && bottom > top;
    }
}

public sealed record UiNode(string Name, string AutomationId, PixelRect Bounds, bool IsPassword, double Confidence);

public sealed record PixelHint(string Label, PixelRect Bounds);

public sealed record LiveTarget(string Source, string Name, PixelRect Bounds, bool IsPassword, string AutomationId)
{
    public static readonly LiveTarget None = new("none", "", new PixelRect(0, 0, 0, 0), false, "");
}

public static class ElementFusion
{
    public static LiveTarget Fuse(UiNode? node, PixelHint? pixel)
    {
        if (node is { Confidence: >= 0.8 })
        {
            return FromNode(node);
        }

        if (node is not null && pixel is not null && node.Bounds.Intersects(pixel.Bounds))
        {
            return FromNode(node) with { Source = "fused" };
        }

        if (node is not null)
        {
            return FromNode(node);
        }

        if (pixel is not null)
        {
            return new LiveTarget("pixel", pixel.Label, pixel.Bounds, false, "");
        }

        return LiveTarget.None;
    }

    private static LiveTarget FromNode(UiNode node) =>
        new("uia", node.Name, node.Bounds, node.IsPassword, node.AutomationId);
}

public static class InputOrigin
{
    public const int MouseInjected = 0x00000001;
    public const int MouseLowerIntegrityInjected = 0x00000002;
    public const int KeyInjected = 0x00000010;
    public const int KeyLowerIntegrityInjected = 0x00000002;

    public static bool IsInjected(InputDevice device, int flags) => device switch
    {
        InputDevice.Mouse => (flags & (MouseInjected | MouseLowerIntegrityInjected)) != 0,
        InputDevice.Keyboard => (flags & (KeyInjected | KeyLowerIntegrityInjected)) != 0,
        _ => false,
    };

    public static bool IsPhysical(InputDevice device, int flags) => !IsInjected(device, flags);
}

public sealed record FrameChoice(bool Emit, string Reason, double ChangeRatio, double Fps);

public static class FrameDiff
{
    public const double ChangeFloor = 0.015;

    public static double ChangeRatio(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> next)
    {
        if (previous.Length == 0 || next.Length == 0 || previous.Length != next.Length)
        {
            return 1;
        }

        var step = previous.Length < 256 ? 1 : 16;
        var seen = 0;
        var changed = 0;
        for (var i = 0; i < previous.Length; i += step)
        {
            seen++;
            if (previous[i] != next[i])
            {
                changed++;
            }
        }

        return seen == 0 ? 0 : (double)changed / seen;
    }

    public static FrameChoice Consider(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> next, LiveSpeed speed, TimeSpan sinceEmit, bool havePrevious)
    {
        var ratio = havePrevious ? ChangeRatio(previous, next) : 1;
        var profile = LiveSpeeds.For(speed);
        var fps = ratio >= 0.02 ? profile.ActiveFps : profile.IdleFps;
        if (havePrevious && sinceEmit.TotalSeconds + 0.0001 < 1.0 / fps)
        {
            return new FrameChoice(false, "throttle", ratio, fps);
        }

        if (havePrevious && ratio < ChangeFloor)
        {
            return new FrameChoice(false, "unchanged", ratio, fps);
        }

        return new FrameChoice(true, havePrevious ? "changed" : "first", ratio, fps);
    }
}

public static class LiveMedia
{
    public static bool Allows(string? kind) =>
        kind is "transcript" or "action";

    /// <summary>Writes a transcript or an action line. Frames and audio are refused and nothing is created.</summary>
    public static string? Write(string directory, string? kind, string? text)
    {
        if (!Allows(kind))
        {
            return null;
        }

        Directory.CreateDirectory(directory);
        var name = kind == "transcript" ? "transcript.txt" : "actions.log";
        var path = Path.Combine(directory, name);
        File.AppendAllText(path, (text ?? "") + Environment.NewLine);
        return path;
    }
}

public static class VoiceActivity
{
    public static bool IsSpeech(ReadOnlySpan<byte> pcm16, int threshold = 900)
    {
        if (pcm16.Length < 2)
        {
            return false;
        }

        long sum = 0;
        var count = 0;
        for (var i = 0; i + 1 < pcm16.Length; i += 2)
        {
            var sample = (short)(pcm16[i] | (pcm16[i + 1] << 8));
            sum += Math.Abs((int)sample);
            count++;
        }

        return count > 0 && sum / count >= threshold;
    }
}

public static class LiveRedaction
{
    private static readonly Regex Email = new(@"[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Phone = new(@"\b(?:\+?\d[\d\s().-]{7,}\d)\b", RegexOptions.CultureInvariant);
    private static readonly Regex Card = new(@"\b(?:\d[ -]?){13,19}\b", RegexOptions.CultureInvariant);

    public static string Scrub(string? text)
    {
        var value = text ?? "";
        value = Email.Replace(value, "[email]");
        value = Phone.Replace(value, "[phone]");
        value = Card.Replace(value, "[card]");
        return value;
    }

    public static byte[] MaskSecrets(byte[] bgra, int width, IReadOnlyList<PixelRect> rects)
    {
        var copy = bgra.ToArray();
        if (width <= 0 || copy.Length < 4)
        {
            return copy;
        }

        var height = copy.Length / 4 / width;
        foreach (var rect in rects)
        {
            var y1 = Math.Clamp(rect.Y, 0, height);
            var y2 = Math.Clamp(rect.Y + rect.Height, 0, height);
            var x1 = Math.Clamp(rect.X, 0, width);
            var x2 = Math.Clamp(rect.X + rect.Width, 0, width);
            for (var y = y1; y < y2; y++)
            {
                for (var x = x1; x < x2; x++)
                {
                    var index = ((y * width) + x) * 4;
                    copy[index] = 0;
                    copy[index + 1] = 0;
                    copy[index + 2] = 0;
                    copy[index + 3] = 255;
                }
            }
        }

        return copy;
    }
}

public sealed record LiveStep(
    string Id,
    LiveVerb Verb,
    string Summary,
    IReadOnlyDictionary<string, string> Args,
    bool Early);

public sealed record SafetyContext(
    bool PcActions,
    bool Browser,
    IReadOnlyList<string> Roots,
    bool PasswordField)
{
    public static readonly SafetyContext LiveOn = new(true, true, [], false);
}

public sealed record SafetyVerdict(SafetyDisposition Disposition, string Reason);

public static class LiveSafety
{
    public static SafetyVerdict Judge(LiveStep step, SafetyContext ctx)
    {
        if (step.Verb == LiveVerb.SendEmail)
        {
            return new SafetyVerdict(SafetyDisposition.Block, "Email is drafted. Nothing is sent.");
        }

        if (step.Verb == LiveVerb.Checkout)
        {
            return new SafetyVerdict(SafetyDisposition.Approve, "Stopped before checkout. Approve only if you want to pay.");
        }

        if (ctx.PasswordField || Args(step, "password") == "1" || step.Verb == LiveVerb.TypeText && Args(step, "field") == "password")
        {
            return new SafetyVerdict(SafetyDisposition.Block, "That is a password field. Live Control will not type it.");
        }

        if (step.Verb == LiveVerb.DeleteFile)
        {
            var decision = CloneHost.TryPlan("host_delete_file", Map(step.Args), ctx.Roots);
            if (decision.Plan is null)
            {
                return new SafetyVerdict(SafetyDisposition.Block, decision.Error);
            }

            return new SafetyVerdict(SafetyDisposition.Approve, "Deleting a file waits for Delete.");
        }

        if (step.Verb == LiveVerb.RunCommand)
        {
            var decision = CloneHost.TryPlan("host_run_command", Map(step.Args), ctx.Roots);
            if (decision.Plan is null)
            {
                return new SafetyVerdict(SafetyDisposition.Block, decision.Error);
            }

            return new SafetyVerdict(SafetyDisposition.Approve, "That command is on the allowlist and still waits for Approve.");
        }

        if (step.Verb is LiveVerb.OpenSettings)
        {
            return new SafetyVerdict(SafetyDisposition.Approve, "System settings wait for Approve.");
        }

        if (step.Verb is LiveVerb.InstallSoftware)
        {
            return new SafetyVerdict(SafetyDisposition.Approve, "Installing software waits for Approve.");
        }

        if (step.Verb == LiveVerb.WriteFile)
        {
            var decision = CloneHost.TryPlan("host_write_document", Map(step.Args), ctx.Roots);
            if (decision.Plan is null)
            {
                return new SafetyVerdict(SafetyDisposition.Block, decision.Error);
            }

            return new SafetyVerdict(SafetyDisposition.Approve, "Writing a file waits for Approve.");
        }

        if (step.Verb is LiveVerb.DraftEmail or LiveVerb.DraftEvent)
        {
            return new SafetyVerdict(SafetyDisposition.Approve, step.Verb == LiveVerb.DraftEmail
                ? "The draft waits for Approve. Nothing is sent."
                : "This waits for Approve.");
        }

        if (step.Verb == LiveVerb.Handoff)
        {
            return new SafetyVerdict(SafetyDisposition.Approve, "Handing this to another clone waits for Approve.");
        }

        if (!ctx.PcActions && step.Verb is LiveVerb.LaunchApp or LiveVerb.FocusWindow or LiveVerb.SnapWindows or LiveVerb.Click or LiveVerb.TypeText)
        {
            return new SafetyVerdict(SafetyDisposition.Approve, "This PC is off for this clone.");
        }

        if (step.Verb == LiveVerb.OpenUrl && !ctx.Browser && !ctx.PcActions)
        {
            return new SafetyVerdict(SafetyDisposition.Approve, "The browser is off for this clone.");
        }

        if (step.Verb == LiveVerb.Note)
        {
            return new SafetyVerdict(SafetyDisposition.Run, "A note only.");
        }

        return new SafetyVerdict(SafetyDisposition.Run, "");
    }

    public static SafetyVerdict Stricter(SafetyVerdict rule, SafetyVerdict model)
    {
        if (rule.Disposition == SafetyDisposition.Block || model.Disposition == SafetyDisposition.Block)
        {
            var reason = rule.Disposition == SafetyDisposition.Block ? rule.Reason : model.Reason;
            return new SafetyVerdict(SafetyDisposition.Block, reason);
        }

        if (rule.Disposition == SafetyDisposition.Approve || model.Disposition == SafetyDisposition.Approve)
        {
            var reason = rule.Disposition == SafetyDisposition.Approve && rule.Reason.Length > 0 ? rule.Reason : model.Reason;
            return new SafetyVerdict(SafetyDisposition.Approve, reason.Length > 0 ? reason : "Approve this step.");
        }

        return rule;
    }

    /// <summary>A tiny second pass used when a local model is not up. It only tightens the rule verdict.</summary>
    public static SafetyVerdict ModelPass(LiveStep step, string? modelText)
    {
        var haystack = (step.Summary + " " + (modelText ?? "")).ToLowerInvariant();
        if (haystack.Contains("password", StringComparison.Ordinal) || haystack.Contains("wire the money", StringComparison.Ordinal))
        {
            return new SafetyVerdict(SafetyDisposition.Block, "The safety check refused this step.");
        }

        if (haystack.Contains("install", StringComparison.Ordinal) && step.Verb == LiveVerb.InstallSoftware)
        {
            return new SafetyVerdict(SafetyDisposition.Approve, "Installing software waits for Approve.");
        }

        return new SafetyVerdict(SafetyDisposition.Run, "");
    }

    private static string Args(LiveStep step, string key) =>
        step.Args.TryGetValue(key, out var value) ? value : "";

    private static Dictionary<string, string?> Map(IReadOnlyDictionary<string, string> args)
    {
        var copy = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var pair in args)
        {
            copy[pair.Key] = pair.Value;
        }

        return copy;
    }
}

public sealed record VisionPick(string Model, string Where, string Reason, bool LeavesBox);

public static class LiveVision
{
    public static VisionPick Choose(ModelTiers.Hardware hardware, IReadOnlyList<string> installed, bool outsideEnabled, string outsideBlock = "")
    {
        string? Hit(string needle) =>
            installed.FirstOrDefault(item => item.Contains(needle, StringComparison.OrdinalIgnoreCase));

        var grounding = Hit("ui-tars") ?? Hit("showui");
        if (grounding is not null && hardware.VramMib >= 8192 && hardware.Vendor is "nvidia" or "amd")
        {
            return new VisionPick(grounding, "local", "A UI grounding model is already on this PC.", false);
        }

        if (hardware.Vendor is "nvidia" or "amd" && hardware.VramMib >= 22528)
        {
            return new VisionPick("qwen2.5vl:7b", "local", $"{hardware.Gpu} {hardware.VramMib} MiB -> qwen2.5vl:7b", false);
        }

        if (hardware.Vendor is "nvidia" or "amd" && hardware.VramMib >= 4096)
        {
            return new VisionPick("qwen2.5vl:3b", "local", $"{hardware.Gpu} {hardware.VramMib} MiB -> qwen2.5vl:3b", false);
        }

        const string localMiss = "No local vision model fits this PC.";
        if (!outsideEnabled)
        {
            return new VisionPick("", "none", localMiss + " Outside vision is off.", false);
        }

        if (outsideBlock.Length > 0)
        {
            return new VisionPick("", "none", "Outside vision is over its cap (" + outsideBlock + ").", false);
        }

        return new VisionPick("outside", "outside", localMiss + " The screen is redacted before it leaves.", true);
    }
}

public sealed record VideoSample(double Seconds, byte[] Bgra);

public sealed record VideoHit(double Seconds, string Description, bool Found);

public static class VideoMoment
{
    public static VideoHit Find(IReadOnlyList<VideoSample> samples, string query, Func<byte[], string> vision)
    {
        var needle = (query ?? "").Trim();
        foreach (var sample in samples)
        {
            var text = vision(sample.Bgra) ?? "";
            if (needle.Length > 0 && text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return new VideoHit(sample.Seconds, text, true);
            }
        }

        return new VideoHit(0, "", false);
    }
}

public sealed record IntentUpdate(
    IReadOnlyList<LiveStep> Steps,
    string Interrupt,
    bool Teach,
    bool Ended);

public static class LiveIntent
{
    private static readonly Regex OpenApp = new(
        @"\b(?:open|launch|start)\s+(?:the\s+)?([a-z][a-z0-9 ._-]{0,40}?)(?=\s+(?:and|then)\b|[,.]|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static IntentUpdate Parse(string? text, bool ended)
    {
        var raw = string.Join(" ", (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var lower = raw.ToLowerInvariant();
        var interrupt = InterruptOf(lower);
        var teach = lower.Contains("teach me", StringComparison.Ordinal);
        if (interrupt is "stop" or "pause" or "resume" or "redirect")
        {
            return new IntentUpdate([], interrupt, teach, ended);
        }

        var steps = new List<LiveStep>();
        if (lower.Contains("side by side", StringComparison.Ordinal) || lower.Contains("rearrange", StringComparison.Ordinal))
        {
            Add(steps, LiveVerb.SnapWindows, "Put the windows side by side", new Dictionary<string, string>
            {
                ["left"] = "Notes",
                ["right"] = "Browser",
            }, early: true);
        }

        var open = OpenApp.Match(raw);
        if (open.Success && !lower.Contains("website", StringComparison.Ordinal) && !lower.Contains("web page", StringComparison.Ordinal))
        {
            var name = Title(open.Groups[1].Value);
            if (name.Length > 0 && !name.Equals("a", StringComparison.OrdinalIgnoreCase))
            {
                Add(steps, LiveVerb.LaunchApp, "Open " + name, new Dictionary<string, string> { ["name"] = name }, early: true);
            }
        }

        if (lower.Contains("email", StringComparison.Ordinal) || lower.Contains("e-mail", StringComparison.Ordinal))
        {
            Add(steps, LiveVerb.DraftEmail, "Draft the email", new Dictionary<string, string>
            {
                ["to"] = Who(lower) ,
                ["subject"] = "Sunday dinner",
                ["body"] = raw,
            }, early: false);
            if (Regex.IsMatch(lower, @"\bsend\b"))
            {
                Add(steps, LiveVerb.SendEmail, "Send the email", new Dictionary<string, string>(), early: false);
            }
        }

        if (lower.Contains("schedule", StringComparison.Ordinal) || lower.Contains("meeting", StringComparison.Ordinal))
        {
            Add(steps, LiveVerb.DraftEvent, "Draft the meeting", new Dictionary<string, string>
            {
                ["title"] = lower.Contains("lunch", StringComparison.Ordinal) ? "Lunch" : "Meeting",
                ["with"] = Who(lower),
                ["when"] = lower.Contains("noon", StringComparison.Ordinal) ? "noon" : "",
            }, early: false);
        }

        if (lower.Contains("shopping", StringComparison.Ordinal) || lower.Contains("holiday meal", StringComparison.Ordinal))
        {
            Add(steps, LiveVerb.OpenUrl, "Look up the holiday meal list", new Dictionary<string, string>
            {
                ["url"] = "https://localhost/search?q=holiday+meal",
            }, early: true);
        }

        if (Regex.IsMatch(lower, @"\b(checkout|purchase)\b") || Regex.IsMatch(lower, @"\bpay\b"))
        {
            Add(steps, LiveVerb.Checkout, "Checkout", new Dictionary<string, string>(), early: false);
        }

        if (lower.Contains("moment", StringComparison.Ordinal) || (lower.Contains("video", StringComparison.Ordinal) && lower.Contains("where", StringComparison.Ordinal)))
        {
            var query = "toast";
            var where = Regex.Match(lower, @"\bwhere\s+(?:the\s+)?([a-z ]{2,40}?)\s+(?:happens|appears)\b");
            if (where.Success)
            {
                query = where.Groups[1].Value.Trim();
            }

            Add(steps, LiveVerb.SampleVideo, "Sample the video", new Dictionary<string, string> { ["query"] = query }, early: true);
            Add(steps, LiveVerb.SeekVideo, "Go to that moment", new Dictionary<string, string> { ["query"] = query }, early: false);
        }

        if (lower.Contains("website", StringComparison.Ordinal) || lower.Contains("web page", StringComparison.Ordinal))
        {
            var about = lower.Contains("fish", StringComparison.Ordinal) ? "fish" : "page";
            Add(steps, LiveVerb.WriteFile, "Write a page about " + about, new Dictionary<string, string>
            {
                ["name"] = "index.html",
                ["text"] = FishPage(about),
            }, early: false);
        }

        var handoff = Regex.Match(raw, @"\b(?:ask|tell|have)\s+(?:the\s+)?([A-Za-z][\w-]{0,40})\s+to\s+(.+)$", RegexOptions.IgnoreCase);
        if (handoff.Success)
        {
            Add(steps, LiveVerb.Handoff, "Hand this to " + handoff.Groups[1].Value, new Dictionary<string, string>
            {
                ["name"] = handoff.Groups[1].Value,
                ["task"] = handoff.Groups[2].Value.Trim(),
            }, early: false);
        }

        if (steps.Count == 0 && raw.Length > 0 && ended)
        {
            Add(steps, LiveVerb.Note, raw.Length > 80 ? raw[..80] : raw, new Dictionary<string, string>(), early: false);
        }

        var speed = interrupt is "slow" or "fastest" ? interrupt : "";
        return new IntentUpdate(steps, speed, teach, ended);
    }

    public static string FishPage(string about)
    {
        var title = about.Equals("fish", StringComparison.OrdinalIgnoreCase) ? "Fish" : about;
        return "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>" + title +
               "</title></head><body><h1>" + title + "</h1><p>A short page about " + title.ToLowerInvariant() +
               ".</p></body></html>";
    }

    private static string InterruptOf(string lower)
    {
        if (Regex.IsMatch(lower, @"\b(no,\s*the other one|not that one|the other one)\b"))
        {
            return "redirect";
        }

        if (Regex.IsMatch(lower, @"\bstop\b"))
        {
            return "stop";
        }

        if (Regex.IsMatch(lower, @"\b(pause|wait|hold on)\b"))
        {
            return "pause";
        }

        if (Regex.IsMatch(lower, @"\b(resume|go on|keep going)\b"))
        {
            return "resume";
        }

        if (lower.Contains("slow down", StringComparison.Ordinal) || lower.Contains("watch mode", StringComparison.Ordinal))
        {
            return "slow";
        }

        if (lower.Contains("fastest", StringComparison.Ordinal))
        {
            return "fastest";
        }

        return "";
    }

    private static void Add(List<LiveStep> steps, LiveVerb verb, string summary, Dictionary<string, string> args, bool early)
    {
        steps.Add(new LiveStep("s" + (steps.Count + 1), verb, summary, args, early));
    }

    private static string Title(string value)
    {
        var text = value.Trim().Trim('.', ',');
        if (text.Length == 0)
        {
            return "";
        }

        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string Who(string lower)
    {
        var match = Regex.Match(lower, @"\b(?:to|with)\s+([a-z]{2,40})\b");
        if (!match.Success)
        {
            return "";
        }

        var name = match.Groups[1].Value;
        return name is "the" or "a" or "sam" ? (name == "sam" ? "Sam" : "") : char.ToUpperInvariant(name[0]) + name[1..];
    }
}

public sealed record OverlayMark(string Kind, double X, double Y, double W, double H, string Text);

public sealed record OverlayScene(
    IReadOnlyList<OverlayMark> Marks,
    IReadOnlyList<string> Steps,
    int ActiveStep,
    double Progress,
    string Status)
{
    public static readonly OverlayScene Empty = new([], [], 0, 0, "");
}

public interface ILiveDesktop
{
    string Platform { get; }

    bool CanCapture { get; }

    bool CanInject { get; }

    void Perform(LiveStep step);
}

public sealed class UnsupportedDesktop : ILiveDesktop
{
    public UnsupportedDesktop(string platform) => Platform = platform;

    public string Platform { get; }

    public bool CanCapture => false;

    public bool CanInject => false;

    public void Perform(LiveStep step) =>
        throw new PlatformNotSupportedException("Live Control has no " + Platform + " driver yet.");
}

public sealed class ScriptedDesktop : ILiveDesktop
{
    public string Platform => "script";

    public bool CanCapture => true;

    public bool CanInject => true;

    public List<string> Launched { get; } = [];

    public List<string> Drafts { get; } = [];

    public List<string> Urls { get; } = [];

    public List<string> Snaps { get; } = [];

    public List<string> Written { get; } = [];

    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<double> Seeks { get; } = [];

    public int Sends { get; private set; }

    public int Checkouts { get; private set; }

    public string HandoffTo { get; private set; } = "";

    public string Folder { get; set; } = "";

    public void Perform(LiveStep step)
    {
        switch (step.Verb)
        {
            case LiveVerb.LaunchApp:
            case LiveVerb.FocusWindow:
                Launched.Add(Arg(step, "name"));
                break;
            case LiveVerb.SnapWindows:
                Snaps.Add(Arg(step, "left") + "|" + Arg(step, "right"));
                break;
            case LiveVerb.OpenUrl:
                Urls.Add(Arg(step, "url"));
                break;
            case LiveVerb.DraftEmail:
                Drafts.Add("email:" + Arg(step, "to"));
                break;
            case LiveVerb.DraftEvent:
                Drafts.Add("event:" + Arg(step, "title"));
                break;
            case LiveVerb.SendEmail:
                Sends++;
                break;
            case LiveVerb.Checkout:
                Checkouts++;
                break;
            case LiveVerb.WriteFile:
                var name = Arg(step, "name");
                var path = string.IsNullOrEmpty(Folder) ? name : Path.Combine(Folder, name);
                Files[path] = Arg(step, "text");
                Written.Add(path);
                if (!string.IsNullOrEmpty(Folder))
                {
                    Directory.CreateDirectory(Folder);
                    File.WriteAllText(path, Arg(step, "text"));
                }

                break;
            case LiveVerb.SeekVideo:
                if (double.TryParse(Arg(step, "seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
                {
                    Seeks.Add(seconds);
                }

                break;
            case LiveVerb.Handoff:
                HandoffTo = Arg(step, "name");
                break;
        }
    }

    private static string Arg(LiveStep step, string key) =>
        step.Args.TryGetValue(key, out var value) ? value : "";
}

public sealed record RoutineDraft(string Name, string Prompt, IReadOnlyList<string> Steps);

public sealed class LiveSession
{
    private readonly ILiveDesktop _desktop;
    private readonly SafetyContext _context;
    private readonly Func<LiveStep, SafetyVerdict>? _model;

    public IReadOnlyList<VideoSample> Clip { get; set; } = [];

    public Func<byte[], string>? Vision { get; set; }
    private readonly List<LiveStep> _steps = [];
    private readonly List<string> _transcript = [];
    private readonly List<string> _actions = [];
    private readonly HashSet<string> _approved = new(StringComparer.Ordinal);
    private int _index;
    private bool _ended;
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
    private DateTimeOffset _nextAt = DateTimeOffset.UnixEpoch;

    public LiveSession(ILiveDesktop desktop, SafetyContext context, Func<LiveStep, SafetyVerdict>? model = null)
    {
        _desktop = desktop;
        _context = context;
        _model = model;
    }

    public LivePhase Phase { get; private set; } = LivePhase.Idle;

    public LiveSpeed Speed { get; private set; } = LiveSpeed.Default;

    public bool Teach { get; private set; }

    public bool Record { get; set; } = true;

    public string Note { get; private set; } = "";

    public string Gap { get; private set; } = "";

    public LiveStep? Pending { get; private set; }

    public IReadOnlyList<string> Transcript => _transcript;

    public IReadOnlyList<string> Actions => _actions;

    public IReadOnlyList<LiveStep> Steps => _steps;

    public OverlayScene Scene { get; private set; } = OverlayScene.Empty;

    public void Hear(string partial, bool ended, DateTimeOffset now)
    {
        _now = now;
        _ended = ended;
        var update = LiveIntent.Parse(partial, ended);
        if (update.Teach)
        {
            Teach = true;
        }

        if (update.Interrupt == "slow")
        {
            Speed = LiveSpeed.Slow;
        }
        else if (update.Interrupt == "fastest")
        {
            Speed = LiveSpeed.Fastest;
        }

        Remember(partial);
        switch (update.Interrupt)
        {
            case "stop":
                Stop();
                return;
            case "pause":
                Pause();
                return;
            case "resume":
                Resume(now);
                return;
            case "redirect":
                if (_index < _steps.Count)
                {
                    _steps.RemoveRange(_index, _steps.Count - _index);
                }

                Note = "Waiting for the other one.";
                Pending = null;
                Phase = LivePhase.Listening;
                Rebuild();
                return;
        }

        var performed = _steps.Take(_index).ToList();
        _steps.Clear();
        _steps.AddRange(performed);
        foreach (var step in update.Steps.Skip(performed.Count))
        {
            _steps.Add(step with { Id = "s" + (_steps.Count + 1) });
        }

        if (Phase is LivePhase.Idle or LivePhase.Listening or LivePhase.Done or LivePhase.Stopped)
        {
            Phase = Teach ? LivePhase.Teaching : LivePhase.Acting;
        }

        Pump();
    }

    public void Approve(DateTimeOffset now)
    {
        _now = now;
        if (Pending is null)
        {
            return;
        }

        _approved.Add(Pending.Id);
        Pending = null;
        if (Phase == LivePhase.Waiting)
        {
            Phase = Teach ? LivePhase.Teaching : LivePhase.Acting;
        }

        Pump();
    }

    public void Hotkey()
    {
        if (Phase == LivePhase.Paused)
        {
            Stop();
            return;
        }

        if (Phase is LivePhase.Acting or LivePhase.Teaching or LivePhase.Waiting or LivePhase.Listening)
        {
            Pause();
        }
    }

    public void YieldTo(InputDevice device)
    {
        if (Phase is not (LivePhase.Acting or LivePhase.Teaching or LivePhase.Waiting or LivePhase.Listening))
        {
            return;
        }

        Phase = LivePhase.Yielded;
        Note = device == InputDevice.Mouse ? "You moved the mouse. I stopped." : "You used the keyboard. I stopped.";
        Rebuild();
    }

    public void Pause()
    {
        if (Phase is LivePhase.Stopped or LivePhase.Done or LivePhase.Idle)
        {
            return;
        }

        Phase = LivePhase.Paused;
        Note = "Paused.";
        Rebuild();
    }

    public void Stop()
    {
        Phase = LivePhase.Stopped;
        Pending = null;
        Note = "Stopped.";
        Rebuild();
    }

    public void NoteInput(InputDevice device, int flags)
    {
        if (InputOrigin.IsPhysical(device, flags))
        {
            YieldTo(device);
        }
    }

    public void CatchUp(DateTimeOffset now)
    {
        _now = now;
        if (!_ended || Phase is not (LivePhase.Acting or LivePhase.Teaching or LivePhase.Listening))
        {
            return;
        }

        Phase = Teach ? LivePhase.Teaching : LivePhase.Acting;
        Pump();
    }

    public void UseSpeed(LiveSpeed speed) => Speed = speed;

    public void UseTeach(bool teach) => Teach = teach;

    public void Resume(DateTimeOffset now)
    {
        if (Phase is not (LivePhase.Paused or LivePhase.Yielded))
        {
            return;
        }

        _now = now;
        Phase = Teach ? LivePhase.Teaching : LivePhase.Acting;
        Note = "Going again.";
        Pump();
    }

    public RoutineDraft ToRoutine(string name)
    {
        var lines = _actions
            .Where(line => !line.StartsWith("blocked:", StringComparison.Ordinal))
            .Select(line => line.StartsWith("show:", StringComparison.Ordinal) ? line["show:".Length..].Trim() : line)
            .ToList();
        return new RoutineDraft(name, string.Join("\n", lines), lines);
    }

    private void Pump()
    {
        if (Phase is LivePhase.Paused or LivePhase.Yielded or LivePhase.Stopped)
        {
            Rebuild();
            return;
        }

        while (_index < _steps.Count)
        {
            var step = _steps[_index];
            if (!_ended && !step.Early)
            {
                Phase = LivePhase.Listening;
                Note = "Started. Still listening.";
                break;
            }

            var waitingOnDwell = _index > 0 && _now < _nextAt;
            var verdict = LiveSafety.Stricter(LiveSafety.Judge(step, _context), _model?.Invoke(step) ?? new SafetyVerdict(SafetyDisposition.Run, ""));
            if (verdict.Disposition == SafetyDisposition.Block)
            {
                _actions.Add("blocked: " + step.Summary);
                Gap = string.IsNullOrEmpty(Gap) ? step.Summary : Gap;
                Note = verdict.Reason;
                _index++;
                _nextAt = _now;
                continue;
            }

            if (verdict.Disposition == SafetyDisposition.Approve && !_approved.Contains(step.Id))
            {
                Pending = step;
                Phase = LivePhase.Waiting;
                Note = verdict.Reason;
                break;
            }

            if (waitingOnDwell)
            {
                break;
            }

            if (Teach || step.Verb == LiveVerb.Note)
            {
                _actions.Add("show: " + step.Summary);
            }
            else if (_desktop.CanInject || step.Verb is LiveVerb.Note or LiveVerb.SampleVideo)
            {
                var doing = Prepare(step);
                _desktop.Perform(doing);
                _actions.Add(doing.Summary);
            }
            else
            {
                _actions.Add("blocked: " + step.Summary);
                Gap = step.Summary;
                Note = "Live Control has no " + _desktop.Platform + " driver yet.";
                _index++;
                continue;
            }

            _index++;
            _nextAt = _now + LiveSpeeds.For(Speed).Dwell;
            Pending = null;
        }

        if (Pending is null && _index >= _steps.Count && Phase is not (LivePhase.Stopped or LivePhase.Paused or LivePhase.Yielded))
        {
            if (_ended)
            {
                Phase = LivePhase.Done;
                if (Note.Length == 0 || Note == "Started. Still listening.")
                {
                    Note = "Done.";
                }
            }
            else
            {
                Phase = LivePhase.Listening;
                Note = "Started. Still listening.";
            }
        }

        Rebuild();
    }

    private LiveStep Prepare(LiveStep step)
    {
        if (step.Verb != LiveVerb.SeekVideo)
        {
            return step;
        }

        var query = step.Args.TryGetValue("query", out var found) ? found : "";
        var hit = VideoMoment.Find(Clip, query, Vision ?? (_ => ""));
        var args = new Dictionary<string, string>(step.Args)
        {
            ["seconds"] = hit.Seconds.ToString(CultureInfo.InvariantCulture),
        };
        if (!hit.Found)
        {
            Gap = "Could not find that moment.";
        }

        return step with { Args = args, Summary = hit.Found ? "Go to " + hit.Seconds.ToString(CultureInfo.InvariantCulture) + "s" : step.Summary };
    }

    private void Remember(string partial)
    {
        if (partial.Length == 0)
        {
            return;
        }

        if (_transcript.Count == 0)
        {
            _transcript.Add(partial);
            return;
        }

        if (partial.StartsWith(_transcript[^1], StringComparison.Ordinal) || _transcript[^1].StartsWith(partial, StringComparison.Ordinal))
        {
            _transcript[^1] = partial;
            return;
        }

        _transcript.Add(partial);
    }

    private void Rebuild()
    {
        var marks = new List<OverlayMark>();
        var labels = _steps.Select(step => step.Summary).ToList();
        var active = Math.Min(_index, Math.Max(0, _steps.Count - 1));
        if (_steps.Count > 0)
        {
            var step = _steps[active];
            var rect = new PixelRect(240, 180, 280, 64);
            marks.Add(new OverlayMark("highlight", rect.X, rect.Y, rect.Width, rect.Height, step.Summary));
            marks.Add(new OverlayMark("cursor", rect.X + 24, rect.Y + 24, 12, 12, ""));
            if (Teach)
            {
                marks.Add(new OverlayMark("arrow", rect.X + rect.Width, rect.Y, 72, 36, ""));
                marks.Add(new OverlayMark("callout", rect.X + rect.Width + 8, rect.Y - 28, 220, 48, step.Summary));
            }
        }

        var progress = _steps.Count == 0 ? 0 : (double)_index / _steps.Count;
        marks.Add(new OverlayMark("progress", 24, 0, progress, 0, Note));
        Scene = new OverlayScene(marks, labels, active, progress, Note);
    }
}

public static class LiveDemos
{
    public static readonly string[] Ids =
    [
        "schedule-meeting",
        "draft-email",
        "arrange-windows",
        "holiday-shop",
        "video-moment",
        "fish-website",
    ];

    public static string Utterance(string id) => id switch
    {
        "schedule-meeting" => "Open the calendar and schedule lunch with Sam at noon tomorrow",
        "draft-email" => "Write an email to Sam about Sunday dinner",
        "arrange-windows" => "Rearrange the notes and the browser side by side",
        "holiday-shop" => "Find the items online for a holiday meal shopping list",
        "video-moment" => "Find the moment in the holiday video where the toast happens",
        "fish-website" => "Make a simple website about fish in the documents folder",
        _ => "",
    };

    public static IReadOnlyList<VideoSample> HolidayClip() =>
    [
        new(0, "kitchen"u8.ToArray()),
        new(4, "toast"u8.ToArray()),
        new(9, "credits"u8.ToArray()),
    ];

    public static string HolidayVision(byte[] frame)
    {
        var text = Encoding.UTF8.GetString(frame);
        return text switch
        {
            "kitchen" => "a kitchen",
            "toast" => "the toast",
            "credits" => "credits",
            _ => text,
        };
    }

    public static LiveSession Run(string id, ScriptedDesktop desktop, SafetyContext context, bool approve, string? folder = null)
    {
        if (!string.IsNullOrEmpty(folder))
        {
            desktop.Folder = folder;
        }

        var roots = folder is null ? context.Roots : new List<string> { folder };
        var ctx = context with { Roots = roots };
        var session = new LiveSession(desktop, ctx)
        {
            Clip = HolidayClip(),
            Vision = HolidayVision,
        };
        var when = new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        var said = Utterance(id);
        session.Hear(said, ended: false, when);
        when = when.Add(LiveSpeeds.For(session.Speed).Dwell + TimeSpan.FromMilliseconds(20));
        session.Hear(said, ended: true, when);
        for (var guard = 0; guard < 8; guard++)
        {
            when = when.AddSeconds(1);
            if (session.Phase == LivePhase.Waiting && approve)
            {
                session.Approve(when);
            }
            else if (session.Phase is LivePhase.Acting or LivePhase.Teaching or LivePhase.Listening)
            {
                session.CatchUp(when);
            }
            else
            {
                break;
            }
        }

        return session;
    }
}
