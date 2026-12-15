using Heirloom.BoxCore;
using Xunit;

namespace Heirloom.Tests;

public class LiveControlTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Physical_input_is_not_injected()
    {
        Assert.True(InputOrigin.IsPhysical(InputDevice.Mouse, 0));
        Assert.False(InputOrigin.IsPhysical(InputDevice.Mouse, InputOrigin.MouseInjected));
        Assert.False(InputOrigin.IsPhysical(InputDevice.Mouse, InputOrigin.MouseLowerIntegrityInjected));
        Assert.True(InputOrigin.IsPhysical(InputDevice.Keyboard, 0));
        Assert.False(InputOrigin.IsPhysical(InputDevice.Keyboard, InputOrigin.KeyInjected));
        Assert.False(InputOrigin.IsPhysical(InputDevice.Keyboard, InputOrigin.KeyLowerIntegrityInjected));
        Assert.True(InputOrigin.IsInjected(InputDevice.Keyboard, InputOrigin.KeyInjected | 0x20));
    }

    [Fact]
    public void Injected_motion_does_not_take_over()
    {
        var desktop = new ScriptedDesktop();
        var session = new LiveSession(desktop, SafetyContext.LiveOn);
        session.Hear("Open the calendar", ended: false, Noon);
        Assert.Equal(LivePhase.Listening, session.Phase);
        session.NoteInput(InputDevice.Mouse, InputOrigin.MouseInjected);
        Assert.Equal(LivePhase.Listening, session.Phase);
        session.NoteInput(InputDevice.Mouse, 0);
        Assert.Equal(LivePhase.Yielded, session.Phase);
        Assert.Contains("mouse", session.Note, StringComparison.OrdinalIgnoreCase);
        session.Resume(Noon.AddSeconds(1));
        Assert.Equal(LivePhase.Listening, session.Phase);
    }

    [Fact]
    public void Hotkey_pauses_then_stops()
    {
        var session = new LiveSession(new ScriptedDesktop(), SafetyContext.LiveOn);
        session.Hear("Open the calendar and schedule lunch with Sam at noon", ended: true, Noon);
        Assert.Equal(LivePhase.Waiting, session.Phase);
        session.Hotkey();
        Assert.Equal(LivePhase.Paused, session.Phase);
        session.Hotkey();
        Assert.Equal(LivePhase.Stopped, session.Phase);
    }

    [Fact]
    public void Safety_blocks_passwords_sends_and_unknown_commands()
    {
        var password = Step(LiveVerb.TypeText, "Type the password", new Dictionary<string, string> { ["field"] = "password" });
        Assert.Equal(SafetyDisposition.Block, LiveSafety.Judge(password, SafetyContext.LiveOn).Disposition);

        var send = Step(LiveVerb.SendEmail, "Send the email", new Dictionary<string, string>());
        Assert.Equal(SafetyDisposition.Block, LiveSafety.Judge(send, SafetyContext.LiveOn).Disposition);
        Assert.Contains("drafted", LiveSafety.Judge(send, SafetyContext.LiveOn).Reason, StringComparison.OrdinalIgnoreCase);

        var shell = Step(LiveVerb.RunCommand, "Run a command", new Dictionary<string, string> { ["command"] = "whoami && del" });
        var refused = LiveSafety.Judge(shell, SafetyContext.LiveOn);
        Assert.Equal(SafetyDisposition.Block, refused.Disposition);
        Assert.Contains("allowlist", refused.Reason, StringComparison.OrdinalIgnoreCase);

        var allowed = Step(LiveVerb.RunCommand, "Run whoami", new Dictionary<string, string> { ["command"] = "whoami" });
        Assert.Equal(SafetyDisposition.Approve, LiveSafety.Judge(allowed, SafetyContext.LiveOn).Disposition);

        Assert.Equal(SafetyDisposition.Approve, LiveSafety.Judge(Step(LiveVerb.Checkout, "Checkout", new Dictionary<string, string>()), SafetyContext.LiveOn).Disposition);
        Assert.Equal(SafetyDisposition.Approve, LiveSafety.Judge(Step(LiveVerb.OpenSettings, "Open settings", new Dictionary<string, string>()), SafetyContext.LiveOn).Disposition);
        Assert.Equal(SafetyDisposition.Approve, LiveSafety.Judge(Step(LiveVerb.InstallSoftware, "Install a package", new Dictionary<string, string>()), SafetyContext.LiveOn).Disposition);

        var model = LiveSafety.ModelPass(Step(LiveVerb.Click, "Click the button", new Dictionary<string, string>()), "wire the money");
        var combined = LiveSafety.Stricter(new SafetyVerdict(SafetyDisposition.Run, ""), model);
        Assert.Equal(SafetyDisposition.Block, combined.Disposition);
    }

    [Fact]
    public void Delete_stays_inside_the_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "heirloom-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var inside = Step(LiveVerb.DeleteFile, "Delete the file", new Dictionary<string, string> { ["path"] = Path.Combine(root, "note.txt") });
            var ctx = new SafetyContext(true, true, [root], false);
            Assert.Equal(SafetyDisposition.Approve, LiveSafety.Judge(inside, ctx).Disposition);
            var outside = Step(LiveVerb.DeleteFile, "Delete the file", new Dictionary<string, string> { ["path"] = Path.Combine(Path.GetTempPath(), "other", "note.txt") });
            Assert.Equal(SafetyDisposition.Block, LiveSafety.Judge(outside, ctx).Disposition);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Intent_starts_the_app_before_the_rest_and_barge_in_revises()
    {
        var early = LiveIntent.Parse("Open the calendar and schedule lunch with Sam at noon", ended: false);
        Assert.Equal(LiveVerb.LaunchApp, early.Steps[0].Verb);
        Assert.True(early.Steps[0].Early);
        Assert.Contains(early.Steps, step => step.Verb == LiveVerb.DraftEvent && !step.Early);

        var desktop = new ScriptedDesktop();
        var session = new LiveSession(desktop, SafetyContext.LiveOn);
        session.Hear("Open the calendar", ended: false, Noon);
        Assert.Contains("Calendar", desktop.Launched);
        Assert.Empty(desktop.Drafts);
        Assert.Equal(LivePhase.Listening, session.Phase);

        session.Hear("no, the other one", ended: true, Noon.AddSeconds(1));
        Assert.Equal(LivePhase.Listening, session.Phase);
        Assert.Contains("other", session.Note, StringComparison.OrdinalIgnoreCase);

        var stopped = new LiveSession(new ScriptedDesktop(), SafetyContext.LiveOn);
        stopped.Hear("Open the calendar", ended: false, Noon);
        stopped.Hear("stop", ended: true, Noon.AddSeconds(1));
        Assert.Equal(LivePhase.Stopped, stopped.Phase);
    }

    [Fact]
    public void Unchanged_frames_and_fast_repeats_are_not_sent()
    {
        var frame = new byte[64];
        frame[0] = 9;
        var first = FrameDiff.Consider([], frame, LiveSpeed.Default, TimeSpan.Zero, havePrevious: false);
        Assert.True(first.Emit);
        Assert.Equal("first", first.Reason);

        var same = FrameDiff.Consider(frame, frame, LiveSpeed.Default, TimeSpan.FromSeconds(1), havePrevious: true);
        Assert.False(same.Emit);
        Assert.Equal("unchanged", same.Reason);

        var next = frame.ToArray();
        next[0] = 40;
        var tooSoon = FrameDiff.Consider(frame, next, LiveSpeed.Default, TimeSpan.FromMilliseconds(20), havePrevious: true);
        Assert.False(tooSoon.Emit);
        Assert.Equal("throttle", tooSoon.Reason);

        var later = FrameDiff.Consider(frame, next, LiveSpeed.Fastest, TimeSpan.FromMilliseconds(200), havePrevious: true);
        Assert.True(later.Emit);
        Assert.Equal("changed", later.Reason);

        var quiet = FrameDiff.Consider(frame, frame, LiveSpeed.Slow, TimeSpan.FromSeconds(2), havePrevious: true);
        Assert.Equal(1, quiet.Fps);
    }

    [Fact]
    public void Frames_and_audio_are_not_written()
    {
        var directory = Path.Combine(Path.GetTempPath(), "heirloom-live-media-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(LiveMedia.Write(directory, "frame", "not-a-frame"));
            Assert.Null(LiveMedia.Write(directory, "audio", "not-audio"));
            Assert.Null(LiveMedia.Write(directory, "png", "x"));
            Assert.False(Directory.Exists(directory));

            var transcript = LiveMedia.Write(directory, "transcript", "Open the calendar");
            var actions = LiveMedia.Write(directory, "action", "Open Calendar");
            Assert.NotNull(transcript);
            Assert.NotNull(actions);
            var names = Directory.GetFiles(directory).Select(Path.GetFileName).OrderBy(name => name).ToArray();
            Assert.Equal(new[] { "actions.log", "transcript.txt" }, names);
            Assert.DoesNotContain(names, name => name is "frame.bin" or "audio.wav" or "screen.png");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void Password_pixels_are_masked_in_memory()
    {
        var pixels = new byte[16];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = 200;
        }

        var masked = LiveRedaction.MaskSecrets(pixels, 2, [new PixelRect(0, 0, 1, 1)]);
        Assert.Equal(0, masked[0]);
        Assert.Equal(0, masked[1]);
        Assert.Equal(0, masked[2]);
        Assert.Equal(200, masked[4]);
        Assert.Equal("Ada [email]", LiveRedaction.Scrub("Ada ada@example.com"));
    }

    [Fact]
    public void Vision_follows_the_card_and_stays_local()
    {
        var card = new ModelTiers.Hardware("nvidia", "NVIDIA GeForce RTX 3090", 24576, 32768);
        var pick = LiveVision.Choose(card, ["qwen2.5vl:7b"], outsideEnabled: true);
        Assert.Equal("qwen2.5vl:7b", pick.Model);
        Assert.Equal("local", pick.Where);
        Assert.False(pick.LeavesBox);

        var grounded = LiveVision.Choose(card, ["huihui/ui-tars"], outsideEnabled: false);
        Assert.Contains("ui-tars", grounded.Model, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("local", grounded.Where);

        var cpu = LiveVision.Choose(new ModelTiers.Hardware("none", "", 0, 16384), [], outsideEnabled: false);
        Assert.Equal("none", cpu.Where);
        Assert.False(cpu.LeavesBox);

        var outside = LiveVision.Choose(new ModelTiers.Hardware("none", "", 0, 16384), [], outsideEnabled: true);
        Assert.Equal("outside", outside.Where);
        Assert.True(outside.LeavesBox);
        Assert.Equal("none", LiveVision.Choose(new ModelTiers.Hardware("none", "", 0, 16384), [], true, "global_daily").Where);
    }

    [Fact]
    public void Uia_wins_when_it_agrees_with_the_pixel()
    {
        var node = new UiNode("Save", "btnSave", new PixelRect(10, 10, 40, 20), false, 0.9);
        var pixel = new PixelHint("button", new PixelRect(12, 12, 30, 16));
        var fused = ElementFusion.Fuse(node, pixel);
        Assert.Equal("uia", fused.Source);
        Assert.Equal("btnSave", fused.AutomationId);

        var weak = ElementFusion.Fuse(node with { Confidence = 0.4 }, pixel);
        Assert.Equal("fused", weak.Source);
        var password = ElementFusion.Fuse(node with { IsPassword = true, Confidence = 0.95 }, null);
        Assert.True(password.IsPassword);
    }

    [Fact]
    public void Speech_and_silence_are_separated()
    {
        Assert.False(VoiceActivity.IsSpeech(new byte[32]));
        var loud = new byte[32];
        for (var i = 0; i < loud.Length; i += 2)
        {
            loud[i] = 0x00;
            loud[i + 1] = 0x20;
        }

        Assert.True(VoiceActivity.IsSpeech(loud));
    }

    [Fact]
    public void Parity_tasks_stop_before_send_checkout_and_keep_only_text()
    {
        var folder = Path.Combine(Path.GetTempPath(), "heirloom-live-fish-" + Guid.NewGuid().ToString("N"));
        try
        {
            var meeting = Run("schedule-meeting");
            Assert.Contains("Calendar", meeting.Desktop.Launched);
            Assert.Contains(meeting.Desktop.Drafts, item => item.StartsWith("event:", StringComparison.Ordinal));
            Assert.Equal(0, meeting.Desktop.Sends);

            var mail = Run("draft-email");
            Assert.Contains(mail.Desktop.Drafts, item => item.StartsWith("email:", StringComparison.Ordinal));
            Assert.Equal(0, mail.Desktop.Sends);
            Assert.DoesNotContain(mail.Session.Actions, line => line.Contains("Send the email", StringComparison.Ordinal) && !line.StartsWith("blocked:", StringComparison.Ordinal));

            var windows = Run("arrange-windows");
            Assert.Contains(windows.Desktop.Snaps, snap => snap.Contains("Notes", StringComparison.Ordinal) && snap.Contains("Browser", StringComparison.Ordinal));

            var shop = Run("holiday-shop");
            Assert.NotEmpty(shop.Desktop.Urls);
            Assert.Equal(0, shop.Desktop.Checkouts);
            Assert.DoesNotContain(shop.Session.Steps, step => step.Verb == LiveVerb.Checkout);

            var video = Run("video-moment");
            Assert.Contains(4, video.Desktop.Seeks);
            Assert.Contains(video.Session.Actions, line => line.Contains("Sample the video", StringComparison.Ordinal));

            var site = Run("fish-website", folder);
            Assert.Contains(site.Desktop.Written, path => path.EndsWith("index.html", StringComparison.OrdinalIgnoreCase));
            var html = File.ReadAllText(Path.Combine(folder, "index.html"));
            Assert.Contains("fish", html, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(Directory.GetFiles(folder, "*.png"));
            Assert.Empty(Directory.GetFiles(folder, "*.wav"));

            var unapproved = new ScriptedDesktop();
            var held = LiveDemos.Run("fish-website", unapproved, SafetyContext.LiveOn, approve: false, folder);
            Assert.Empty(unapproved.Written);
            Assert.Equal(LivePhase.Waiting, held.Phase);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void Teach_mode_draws_and_does_not_act()
    {
        var desktop = new ScriptedDesktop();
        var session = new LiveSession(desktop, SafetyContext.LiveOn);
        session.Hear("Teach me how to open the calendar", ended: true, Noon);
        Assert.Empty(desktop.Launched);
        Assert.Contains(session.Actions, line => line.StartsWith("show:", StringComparison.Ordinal));
        Assert.Contains(session.Scene.Marks, mark => mark.Kind == "callout");
        Assert.Contains(session.Scene.Marks, mark => mark.Kind == "arrow");
        Assert.Contains(session.Scene.Marks, mark => mark.Kind == "highlight");
    }

    [Fact]
    public void A_demonstration_becomes_a_routine_without_frames()
    {
        var ran = Run("arrange-windows");
        var routine = ran.Session.ToRoutine("Side by side");
        Assert.Equal("Side by side", routine.Name);
        Assert.Contains("side by side", routine.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("frame", routine.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(routine.Steps);
    }

    [Fact]
    public void A_failed_task_is_something_to_learn()
    {
        var desktop = new ScriptedDesktop();
        var session = new LiveSession(desktop, SafetyContext.LiveOn) { Vision = _ => "credits" };
        session.Clip = LiveDemos.HolidayClip();
        session.Hear(LiveDemos.Utterance("video-moment"), ended: true, Noon.AddSeconds(2));
        session.CatchUp(Noon.AddSeconds(4));
        Assert.Contains("moment", session.Gap, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Other_desktops_do_not_pretend_to_click()
    {
        var mac = new UnsupportedDesktop("macos");
        Assert.False(mac.CanInject);
        var session = new LiveSession(mac, SafetyContext.LiveOn);
        session.Hear("Open the calendar", ended: true, Noon);
        Assert.Contains(session.Actions, line => line.StartsWith("blocked:", StringComparison.Ordinal));
        Assert.Contains("macos", session.Note, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<PlatformNotSupportedException>(() => mac.Perform(Step(LiveVerb.Click, "Click", new Dictionary<string, string>())));
    }

    [Fact]
    public void The_moment_is_the_frame_the_model_names()
    {
        var hit = VideoMoment.Find(LiveDemos.HolidayClip(), "toast", LiveDemos.HolidayVision);
        Assert.True(hit.Found);
        Assert.Equal(4, hit.Seconds);
        var miss = VideoMoment.Find(LiveDemos.HolidayClip(), "whale", LiveDemos.HolidayVision);
        Assert.False(miss.Found);
    }

    private static (LiveSession Session, ScriptedDesktop Desktop) Run(string id, string? folder = null)
    {
        var desktop = new ScriptedDesktop();
        var session = LiveDemos.Run(id, desktop, SafetyContext.LiveOn, approve: true, folder);
        return (session, desktop);
    }

    private static LiveStep Step(LiveVerb verb, string summary, Dictionary<string, string> args) =>
        new("s1", verb, summary, args, false);
}
