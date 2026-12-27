using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Heirloom.BoxCore;
using Heirloom.Services;

using Microsoft.UI.Xaml;

namespace Heirloom.ViewModels;

public sealed class ChatLine
{
    public ChatLine(string role, string text, string citation = "")
    {
        Role = role;
        Text = text;
        Citation = citation;
        var you = role == "you";
        var meta = role is "now" or "work";
        YouVis = you ? Visibility.Visible : Visibility.Collapsed;
        MetaVis = meta ? Visibility.Visible : Visibility.Collapsed;
        OtherVis = !you && !meta ? Visibility.Visible : Visibility.Collapsed;
        CiteVis = string.IsNullOrWhiteSpace(citation) ? Visibility.Collapsed : Visibility.Visible;
    }

    public string Role { get; }
    public string Text { get; }
    public string Citation { get; }
    public string RoleLabel => Role switch
    {
        "you" => "You",
        "twin" => "Twin",
        "work" => "Did",
        "now" => "Now",
        _ => "Assist",
    };
    public bool IsYou => Role == "you";
    public bool IsMeta => Role is "now" or "work";
    public bool IsOther => !IsYou && !IsMeta;
    public bool HasCitation => !string.IsNullOrWhiteSpace(Citation);
    public Visibility YouVis { get; }
    public Visibility MetaVis { get; }
    public Visibility OtherVis { get; }
    public Visibility CiteVis { get; }
    public string Display =>
        RoleLabel + "  ·  " + Text
        + (HasCitation ? "\n" + Citation : "");
}

public partial class TwinViewModel : ObservableObject
{
    private readonly AppHost _host;

    public TwinViewModel(AppHost host, MixerViewModel mixer)
    {
        _host = host;
        Mixer = mixer;
        SpeakReplies = host.Settings.Current.SpeakReplies;
        _vrHydrating = true;
        var vrLaunch = VrModeCore.Launch(host.Settings.Current.VrMode, host.Settings.Current.VrGaze, headsetConnected: true);
        VrMode = vrLaunch.Prefs.Enabled;
        VrGaze = vrLaunch.Prefs.GazeEnabled;
        VrStatus = vrLaunch.Prefs.Enabled
            ? "VR preference is on. The headset view is the browser Room on this PC. This window stays on the normal screen."
            : "VR is off. This window stays on the normal screen.";
        _vrHydrating = false;
        host.Settings.Changed += PullStoredVr;
        Persona = host.Settings.Current.TwinPersona;
        _memorialHydrating = true;
        MemorialPosthumous = string.Equals(
            host.Settings.Current.MemorialMode,
            "posthumous",
            StringComparison.OrdinalIgnoreCase);
        _memorialHydrating = false;
        GroundedOnly = host.CanEdit
            ? host.Settings.Current.GroundedOnly
            : true;
        ApplyAudience();
        NewConversation();
        _ = PullMemorialAsync();
    }

    public MixerViewModel Mixer { get; }
    public PhoneViewModel? Phone { get; set; }
    public ObservableCollection<ChatLine> Lines { get; } = [];
    public IReadOnlyList<string> Personas { get; } = ["family", "formal", "full"];
    public bool CanEdit => _host.CanEdit;
    public event EventHandler? Filed;
    public event EventHandler<VideoJobIntent>? VideoStudioRequested;
    public event EventHandler<ChatFirstRoute>? ChatFirstRequested;
    public event EventHandler? ShareScreenStopRequested;
    public Func<bool>? ShareScreenActive { get; set; }
    public Func<Task<string?>>? CaptureScreenNoteAsync { get; set; }
    public string LastOfferScript => _lastTwinReply;

    public void ApplyAudience()
    {
        OnPropertyChanged(nameof(CanEdit));
        if (!CanEdit && !GroundedOnly)
        {
            GroundedOnly = true;
        }
    }

    [ObservableProperty] private string _draft = "";
    [ObservableProperty] private string _status = "Ready";
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private double _level;
    [ObservableProperty] private string _avatarState = "listening";
    [ObservableProperty] private bool _groundedOnly;
    [ObservableProperty] private bool _speakReplies;
    [ObservableProperty] private bool _vrMode;
    [ObservableProperty] private bool _vrGaze;
    [ObservableProperty] private string _vrStatus = "VR is off. This window stays on the normal screen.";
    [ObservableProperty] private string _persona = "family";
    [ObservableProperty] private bool _memorialPosthumous;
    [ObservableProperty] private string _lastCitation = "No memories cited yet.";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canOfferVideo;
    [ObservableProperty] private bool _hasPending;
    [ObservableProperty] private string _pendingSummary = "";
    private PhoneCallIntent? _pendingCall;
    private long _lastFiled;
    private string _lastTwinReply = "";
    private readonly object _jobGate = new();
    private readonly Queue<string> _jobs = new();
    private int _draining;
    private CancellationTokenSource? _jobCts;
    private int _sitting;
    private bool _pttOpen;
    private bool _vrHydrating;
    private bool _memorialHydrating;

    private void PullStoredVr()
    {
        _vrHydrating = true;
        VrMode = _host.Settings.Current.VrMode;
        VrGaze = _host.Settings.Current.VrGaze;
        _vrHydrating = false;
    }

    partial void OnVrModeChanged(bool value) => ApplyVrSwitch(value, gaze: null);

    partial void OnVrGazeChanged(bool value) => ApplyVrSwitch(enabled: null, gaze: value);

    /// <summary>
    /// Persist the owner's switches. This window has no WebXR session, so the
    /// decision is the settings surface: nothing is launched.
    /// </summary>
    private void ApplyVrSwitch(bool? enabled, bool? gaze)
    {
        if (_vrHydrating)
        {
            return;
        }

        if (!CanEdit)
        {
            _vrHydrating = true;
            VrMode = _host.Settings.Current.VrMode;
            VrGaze = _host.Settings.Current.VrGaze;
            _vrHydrating = false;
            VrStatus = "Heir sitting. VR stays with the owner.";
            return;
        }

        var current = new VrPrefs(_host.Settings.Current.VrMode, _host.Settings.Current.VrGaze);
        var decision = enabled is bool nextEnabled
            ? VrModeCore.Toggle(current, nextEnabled, gesture: true, VrSurface.Settings, sessionActive: false)
            : VrModeCore.Gaze(current, gaze ?? current.GazeEnabled, gesture: true);
        _host.Settings.Current.VrMode = decision.Prefs.Enabled;
        _host.Settings.Current.VrGaze = decision.Prefs.GazeEnabled;
        _host.Settings.Save();
        VrStatus = decision.Prefs.Enabled
            ? "VR preference is on. The headset view is the browser Room on this PC (SteamVR). This window stays on the normal screen."
            : "VR is off. This window stays on the normal screen.";
        _ = PushVrAsync(decision.Prefs);
    }

    private async Task PushVrAsync(VrPrefs prefs)
    {
        try
        {
            if (!_host.Api.HasDeviceToken && !_host.Api.HasSession)
            {
                return;
            }

            await _host.Api.PutAsync("/studio/vr", new { enabled = prefs.Enabled, gaze_enabled = prefs.GazeEnabled }).ConfigureAwait(false);
        }
        catch (Exception)
        {
            /* settings.json already holds the switch. */
        }
    }

    partial void OnGroundedOnlyChanged(bool value)
    {
        if (!CanEdit && !value)
        {
            GroundedOnly = true;
            Status = "Heir sitting. Grounded only — the archive cannot infer.";
            return;
        }

        _host.Settings.Current.GroundedOnly = value;
        _host.Settings.Save();
        Status = value
            ? "Vault only. The twin will not invent."
            : "May infer. Do not leave this on for an heir.";
    }

    partial void OnSpeakRepliesChanged(bool value)
    {
        _host.Settings.Current.SpeakReplies = value;
        _host.Settings.Save();
    }

    partial void OnMemorialPosthumousChanged(bool value)
    {
        if (_memorialHydrating)
        {
            return;
        }

        if (!CanEdit)
        {
            _memorialHydrating = true;
            MemorialPosthumous = string.Equals(
                _host.Settings.Current.MemorialMode,
                "posthumous",
                StringComparison.OrdinalIgnoreCase);
            _memorialHydrating = false;
            Status = "Heir sitting. Memorial mode stays with the owner.";
            return;
        }

        _host.Settings.Current.MemorialMode = value ? "posthumous" : "living";
        _host.Settings.Save();
        Status = value
            ? "Memorial mode. Memories stay in the past."
            : "Living mode. Memory stays separate from what is said now.";
        _ = PushMemorialAsync();
    }

    private async Task ReportCrisisAsync(string text)
    {
        try
        {
            if (_host.Api.HasDeviceToken || _host.Api.HasSession)
            {
                await _host.Api.PostAsync(
                    "/studio/safety-events",
                    new { text, surface = "winui", audience = CanEdit ? "owner" : "heir" }).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception)
        {
            /* Fall through to the local log. The reply already pointed to 988. */
        }

        try
        {
            TwinSafety.WriteLocalFlag(AppPaths.Root, "crisis");
        }
        catch (Exception)
        {
            /* The spoken reply is the help. A log failure must not change it. */
        }
    }

    private async Task PullMemorialAsync()
    {
        try
        {
            if (!_host.Api.HasDeviceToken && !_host.Api.HasSession)
            {
                return;
            }

            var json = await _host.Api.GetAsync("/studio/memorial").ConfigureAwait(true);
            if (json is not { } body || !body.TryGetProperty("settings", out var settings))
            {
                return;
            }

            var mode = settings.TryGetProperty("mode", out var modeEl) ? modeEl.GetString() : "living";
            var date = settings.TryGetProperty("date", out var dateEl) ? dateEl.GetString() : "";
            _host.Settings.Current.MemorialMode = string.Equals(mode, "posthumous", StringComparison.OrdinalIgnoreCase)
                ? "posthumous"
                : "living";
            _host.Settings.Current.MemorialDate = date ?? "";
            _host.Settings.Save();
            _memorialHydrating = true;
            MemorialPosthumous = _host.Settings.Current.MemorialMode == "posthumous";
            _memorialHydrating = false;
        }
        catch (Exception)
        {
            /* This PC keeps the switch in settings.json when the studio is offline. */
        }
    }

    private async Task PushMemorialAsync()
    {
        try
        {
            if (!_host.Api.HasDeviceToken && !_host.Api.HasSession)
            {
                return;
            }

            var body = new Dictionary<string, object>
            {
                ["mode"] = _host.Settings.Current.MemorialMode,
            };
            if (!string.IsNullOrWhiteSpace(_host.Settings.Current.MemorialDate))
            {
                body["date"] = _host.Settings.Current.MemorialDate;
            }

            await _host.Api.PutAsync("/studio/memorial", body).ConfigureAwait(false);
        }
        catch (Exception)
        {
            /* settings.json already holds the switch. */
        }
    }

    partial void OnPersonaChanged(string value)
    {
        _host.Settings.Current.TwinPersona = value;
        _host.Settings.Save();
    }

    public Visibility BusyVis => IsBusy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OfferVideoVis => CanOfferVideo ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PendingVis => HasPending ? Visibility.Visible : Visibility.Collapsed;

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(BusyVis));
        StopJobCommand.NotifyCanExecuteChanged();
    }

    partial void OnHasPendingChanged(bool value)
    {
        OnPropertyChanged(nameof(PendingVis));
        ConfirmCommand.NotifyCanExecuteChanged();
        CancelPendingCommand.NotifyCanExecuteChanged();
        StopJobCommand.NotifyCanExecuteChanged();
    }

    partial void OnCanOfferVideoChanged(bool value)
    {
        OnPropertyChanged(nameof(OfferVideoVis));
        MakeVideoOfLastCommand.NotifyCanExecuteChanged();
    }

    private bool CanStop() => IsBusy && !HasPending;

    [RelayCommand(CanExecute = nameof(HasPending))]
    public async Task ConfirmAsync()
    {
        if (_pendingCall is null || !_pendingCall.Resolved)
        {
            ClearPending();
            return;
        }

        var job = _pendingCall;
        ClearPending();
        if (!CanEdit)
        {
            var heir = "Heir sitting cannot place a call as the Twin.";
            Lines.Add(new ChatLine("work", heir));
            Status = heir;
            return;
        }

        if (Phone is null)
        {
            Status = "Open Phone, then confirm the call.";
            Lines.Add(new ChatLine("work", Status));
            return;
        }

        IsBusy = true;
        SetNow("Placing the call…");
        Status = "Placing the call…";
        try
        {
            var result = await Phone.DialAsync(job.ToE164, job.ContactName).ConfigureAwait(true);
            ClearNow();
            Lines.Add(new ChatLine("work", result));
            Status = result;
            AvatarState = "listening";
        }
        catch (Exception ex)
        {
            ClearNow();
            Status = ex.Message;
            Lines.Add(new ChatLine("work", "The call did not start: " + ex.Message));
            AvatarState = "listening";
        }
        finally
        {
            IsBusy = false;
        }

        await DrainAsync().ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(HasPending))]
    public void CancelPending()
    {
        ClearPending();
        Status = "Cancelled. No call was placed.";
        ClearNow();
        Lines.Add(new ChatLine("work", "Cancelled. I did not place the call."));
        AvatarState = "listening";
        _ = DrainAsync();
    }

    private void ClearPending()
    {
        _pendingCall = null;
        HasPending = false;
        PendingSummary = "";
    }

    [RelayCommand]
    public void NewConversation()
    {
        Interlocked.Increment(ref _sitting);
        if (_pttOpen)
        {
            _pttOpen = false;
            _host.Capture.LevelChanged -= OnLevel;
            _ = _host.Capture.StopPtt();
            IsRecording = false;
            Level = 0;
        }

        try { _jobCts?.Cancel(); } catch { /* disposed */ }
        _jobCts?.Dispose();
        _jobCts = null;
        lock (_jobGate)
        {
            _jobs.Clear();
        }

        ClearPending();
        Lines.Clear();
        Lines.Add(new ChatLine(
            "twin",
            !CanEdit
                ? "This is the archive speaking. I will only use what was filed. I cannot add to it. If I don't remember, I'll say so."
                : "I'm here. Hold to talk, or type. I only remember what you file — a fluent answer is not a memory. If I don't know, I'll say so."));
        LastCitation = "New conversation. Ask does not file. Use File this sitting to keep a turn.";
        Status = CanEdit
            ? "New sitting. Ask retrieves. File this sitting keeps a turn."
            : "Heir sitting. Read-only archive.";
        AvatarState = "listening";
        _lastTwinReply = "";
        CanOfferVideo = false;
    }

    [RelayCommand]
    public async Task SendAsync()
    {
        var text = Draft.Trim();
        if (text.Length == 0)
        {
            Status = "Type a sentence or hold to speak.";
            return;
        }

        Draft = "";
        await TalkAsync(text).ConfigureAwait(true);
    }

    [RelayCommand]
    public void BeginPtt()
    {
        if (_pttOpen)
        {
            return;
        }

        _pttOpen = true;
        IsRecording = true;
        AvatarState = "listening";
        Status = "Recording…";
        _host.Capture.LevelChanged += OnLevel;
        _host.Capture.StartPtt();
        if (!_host.Capture.IsCapturing)
        {
            _host.Capture.LevelChanged -= OnLevel;
            _pttOpen = false;
            IsRecording = false;
            Status = string.IsNullOrWhiteSpace(_host.Capture.LastError)
                ? "Microphone did not open."
                : _host.Capture.LastError;
            AvatarState = "listening";
        }
    }

    [RelayCommand]
    public async Task EndPttAsync()
    {
        if (!_pttOpen)
        {
            return;
        }

        _pttOpen = false;
        _host.Capture.LevelChanged -= OnLevel;
        IsRecording = false;
        Level = 0;
        var wav = _host.Capture.StopPtt();
        if (wav.Length < 2048)
        {
            Status = string.IsNullOrWhiteSpace(_host.Capture.LastError)
                ? "No audio captured. Open Mixer, pick Chat Mic, hold longer, and watch the level move."
                : _host.Capture.LastError;
            AvatarState = "listening";
            return;
        }

        Status = "Transcribing…";
        SetNow("Transcribing the hold.");
        await _host.Whisper.EnsureAsync().ConfigureAwait(true);
        string? text = null;
        var whisperMiss = "";
        if (_host.Whisper.IsReady)
        {
            text = await _host.Whisper.TranscribeAsync(wav).ConfigureAwait(true);
        }
        else
        {
            whisperMiss = string.IsNullOrWhiteSpace(_host.Whisper.LastError)
                ? _host.Whisper.Status
                : _host.Whisper.LastError;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            using var stt = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var fields = new Dictionary<string, string>
            {
                ["stt_only"] = "true",
                ["save_to_archive"] = "false",
                ["audience"] = CanEdit ? "owner" : "heir",
                ["timezone"] = Heirloom.BoxCore.LocalZone.Iana() ?? string.Empty,
            };
            var cloud = await _host.Api.PostMultipartAsync("/companion/voice", "ptt.wav", wav, fields: fields, cancellationToken: stt.Token).ConfigureAwait(true);
            if (cloud is { } json)
            {
                if (json.TryGetProperty("transcript", out var t))
                {
                    text = t.GetString();
                }
                else if (json.TryGetProperty("user_text", out var u))
                {
                    text = u.GetString();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            var fact = VoiceMiss(whisperMiss);
            ClearNow();
            Lines.Add(new ChatLine("twin", fact));
            Status = fact;
            AvatarState = "listening";
            return;
        }

        ClearNow();
        await TalkAsync(text).ConfigureAwait(true);
    }

    public async Task SpeakAsync(string text) => await _host.Speak.SpeakAsync(text).ConfigureAwait(true);

    public void ReceiveCapabilityCue(string lead)
    {
        if (string.IsNullOrWhiteSpace(lead))
        {
            return;
        }

        if (Lines.Count > 0 && Lines[^1].Role == "twin" && Lines[^1].Text == lead)
        {
            return;
        }

        Lines.Add(new ChatLine("twin", lead));
        _lastTwinReply = lead;
        Status = "Twin is guiding this step.";
        AvatarState = "speaking";
    }

    public void OfferModelGuide(string guide)
    {
        if (string.IsNullOrWhiteSpace(guide) || !CanEdit)
        {
            return;
        }

        Lines.Add(new ChatLine("twin", guide));
    }

    private bool TryChatFirst(string text)
    {
        if (ShareScreenCore.IsStopRequest(text))
        {
            ClearNow();
            Lines.Add(new ChatLine("twin", "Stopped sharing. I cannot see this screen."));
            Status = "Share Screen is off.";
            ShareScreenStopRequested?.Invoke(this, EventArgs.Empty);
            return true;
        }

        var route = ChatFirstCore.TryRoute(text);
        if (route is null)
        {
            return false;
        }

        if (route.CapabilityId == "share-screen"
            && ShareScreenActive?.Invoke() == true
            && !ShareScreenCore.IsStopRequest(text))
        {
            return false;
        }

        if (!CanEdit && route.CapabilityId is "letters" or "workstation" or "grok-bot" or "cursor" or "byo-ai" or "share-screen")
        {
            var heir = "That stays with the owner. I can still sit with you and answer from what was filed.";
            ClearNow();
            Lines.Add(new ChatLine("twin", heir));
            Status = heir;
            return true;
        }

        ClearNow();
        ChatFirstRequested?.Invoke(this, route);
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    public void StopJob()
    {
        _jobCts?.Cancel();
        Status = "Stopping this sitting.";
        SetNow("Stopping this sitting.");
    }

    public async Task TalkAsync(string text)
    {
        Lines.Add(new ChatLine("you", text));
        lock (_jobGate)
        {
            _jobs.Enqueue(text);
        }

        if (HasPending)
        {
            Status = "Queued. Confirm or Do not run the waiting call first.";
            SetNow("Queued behind Confirm.");
            return;
        }

        await DrainAsync().ConfigureAwait(true);
    }

    private async Task DrainAsync()
    {
        if (HasPending)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _draining, 1, 0) != 0)
        {
            Status = "Queued behind the current sitting.";
            SetNow("Queued behind the current sitting.");
            return;
        }

        var sitting = _sitting;
        _jobCts?.Dispose();
        _jobCts = new CancellationTokenSource();
        var token = _jobCts.Token;
        IsBusy = true;
        try
        {
            while (!HasPending && !token.IsCancellationRequested && sitting == _sitting)
            {
                string job;
                lock (_jobGate)
                {
                    if (_jobs.Count == 0)
                    {
                        break;
                    }

                    job = _jobs.Dequeue();
                }

                await AnswerAsync(job, token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            if (sitting == _sitting)
            {
                ClearNow();
                Status = "Stopped.";
                Lines.Add(new ChatLine("twin", "Stopped. I did not finish that answer."));
            }
        }
        finally
        {
            IsBusy = false;
            Interlocked.Exchange(ref _draining, 0);
        }

        if (token.IsCancellationRequested || sitting != _sitting)
        {
            return;
        }

        bool more;
        lock (_jobGate)
        {
            more = _jobs.Count > 0 && !HasPending;
        }

        if (more)
        {
            await DrainAsync().ConfigureAwait(true);
        }
    }

    private async Task AnswerAsync(string text, CancellationToken cancellationToken)
    {
        if (TwinSafety.IsCrisis(text))
        {
            var crisisReply = TwinSafety.CrisisReply;
            ClearNow();
            Lines.Add(new ChatLine("twin", crisisReply));
            _lastTwinReply = crisisReply;
            CanOfferVideo = false;
            Status = "Pointed to real help.";
            AvatarState = "speaking";
            if (SpeakReplies && _host.Settings.Current.AllowSpeak)
            {
                await _host.Speak.SpeakAsync(crisisReply).ConfigureAwait(true);
            }

            AvatarState = "listening";
            _ = ReportCrisisAsync(text);
            return;
        }

        if (await TryPhoneAsync(text).ConfigureAwait(true))
        {
            return;
        }

        if (TryChatFirst(text))
        {
            return;
        }

        var asked = text;
        var localPrompt = text;
        if (ShareScreenActive?.Invoke() == true && CaptureScreenNoteAsync is not null)
        {
            var seen = await CaptureScreenNoteAsync().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(seen))
            {
                localPrompt = ShareScreenCore.LocalVisionPrompt(asked, seen);
            }
        }

        if (await TryVideoStudioAsync(text, cancellationToken).ConfigureAwait(true))
        {
            return;
        }

        Status = "Thinking…";
        AvatarState = "thinking";
        SetNow("Thinking from what you filed.");
        await _host.Auth.EnsureFreshAsync(cancellationToken).ConfigureAwait(true);

        if (await TryOwnerBrowseAsync(text, cancellationToken).ConfigureAwait(true))
        {
            return;
        }

        var grounded = GroundedOnly || !CanEdit;
        var audience = CanEdit ? "owner" : "heir";
        var core = TwinPrompt.CoreFrom(
            Persona,
            _host.Settings.Current.PersonalityNotes,
            _host.Settings.Current.ValuesNotes);
        var pack = _host.Vault.BuildPack(asked, core, grounded, audience);
        LastCitation = pack.CitationLine;

        await FireMatchingSkillsAsync(asked).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();

        var styleBlock = "";
        if (CanEdit)
        {
            var styleDoc = await _host.Api.GetSessionAsync("/owner/style", cancellationToken).ConfigureAwait(true);
            if (styleDoc is { } styleJson && styleJson.TryGetProperty("profile", out var profile))
            {
                styleBlock = TwinPrompt.StyleRegister(audience, profile);
            }
        }

        var system = TwinPrompt.System(
            pack,
            "",
            _host.Settings.Current.MemorialMode,
            _host.Settings.Current.MemorialDate,
            styleBlock);
        GriefNotice grief = default;
        if (!CanEdit)
        {
            var turns = 0;
            foreach (var line in Lines)
            {
                if (line.Role == "you")
                {
                    turns++;
                }
            }

            grief = TwinSafety.AssessGrief(asked, turns);
            var turnBlock = TwinSafety.GriefTurnBlock(grief);
            if (!string.IsNullOrEmpty(turnBlock))
            {
                system += "\n" + turnBlock;
            }
        }
        var prompt = "THEY SAID:\n" + localPrompt;

        string? reply = null;
        if (TwinPrompt.MissApplies(audience, grounded, pack.HasPassages))
        {
            reply = TwinPrompt.MissReply(grounded);
        }

        var remoteTwin = BoxLink.TwinUsesRemoteApi(_host.Settings.Current.RunMode);
        var askModel = string.IsNullOrWhiteSpace(reply);
        using var loadingHint = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var loadingTask = askModel ? ShowLoadingHintAsync(loadingHint.Token) : Task.CompletedTask;
        try
        {
            if (string.IsNullOrWhiteSpace(reply) && !remoteTwin)
            {
                await _host.Ollama.ProbeAsync(cancellationToken).ConfigureAwait(true);
                var dedicated = ModelTiers.WantsDedicatedTier(
                    _host.Settings.Current.MachineRole,
                    _host.Settings.Current.DedicatedConsent);
                string tier;
                if (string.IsNullOrWhiteSpace(_host.Settings.Current.ModelTier))
                {
                    var hardware = await ModelTiers.EnsureLocalAsync(dedicated).ConfigureAwait(true);
                    tier = ModelTiers.Recommend(hardware).Id;
                }
                else
                {
                    tier = _host.Settings.Current.ModelTier;
                }
                var model = ModelTiers.PickInstalled(_host.Ollama.Models, tier)
                    ?? _host.Ollama.ChatModel;
                if (_host.Ollama.IsReachable && !string.IsNullOrWhiteSpace(model))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(ChatWait.LocalModel);
                    var local = await _host.Ollama.CompleteDetailedAsync(model, prompt, system, timeout.Token).ConfigureAwait(true);
                    reply = local.Text;
                }
            }

            if (string.IsNullOrWhiteSpace(reply) && (remoteTwin || !grounded || pack.HasPassages))
            {
                var cloud = await AskTwinAsync(text, grounded, audience, pack, cancellationToken).ConfigureAwait(true);
                if (cloud is null && TwinFailure.IsSessionExpired(_host.Api.LastFailure)
                    && await _host.Auth.TryRenewAsync(cancellationToken).ConfigureAwait(true))
                {
                    cloud = await AskTwinAsync(text, grounded, audience, pack, cancellationToken).ConfigureAwait(true);
                }

                if (cloud is { } json && json.TryGetProperty("reply", out var r))
                {
                    reply = r.GetString();
                    if (json.TryGetProperty("brain", out var brainNode))
                    {
                        var brain = brainNode.GetString();
                        if (!string.IsNullOrWhiteSpace(brain))
                        {
                            Status = "Brain " + brain;
                        }
                    }
                }
            }
        }
        finally
        {
            loadingHint.Cancel();
            try
            {
                await loadingTask.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }
        }

        var signInAgain = false;
        var modelStillLoading = false;
        if (string.IsNullOrWhiteSpace(reply))
        {
            var honest = TwinFailure.HonestReply(_host.Ollama.LastError, _host.Api.LastFailure);
            if (honest is not null)
            {
                reply = honest;
                signInAgain = TwinFailure.IsSessionExpired(_host.Api.LastFailure);
                modelStillLoading = !signInAgain;
            }
        }

        if (string.IsNullOrWhiteSpace(reply) && pack.HasPassages)
        {
            reply = QuoteFiled(pack.Passages);
        }

        if (string.IsNullOrWhiteSpace(reply) && grounded)
        {
            reply = TwinPrompt.MissReply(true);
        }

        reply ??= TwinSilence();
        if (!CanEdit && !signInAgain && !modelStillLoading)
        {
            reply = TwinSafety.WithAside(reply, grief);
        }

        var citation = pack.HasPassages ? "Grounded in: " + LastCitation : LastCitation;
        ClearNow();
        if (signInAgain || modelStillLoading)
        {
            Lines.Add(new ChatLine("twin", reply));
            _lastTwinReply = "";
            CanOfferVideo = false;
            Status = signInAgain ? "Sign in again" : TwinFailure.ModelLoading;
            AvatarState = "listening";
            return;
        }

        Lines.Add(new ChatLine("twin", reply, citation));
        _lastTwinReply = reply.Trim();
        CanOfferVideo = CanEdit
            && _lastTwinReply.Length >= 40
            && !_lastTwinReply.Contains("don't remember", StringComparison.OrdinalIgnoreCase);
        Status = pack.HasPassages
            ? "Answered from " + LastCitation
            : grounded
                ? "Nothing matched. I did not treat a guess as a memory."
                : "May infer. Vault had no match. Do not leave this on for an heir.";
        if (CanOfferVideo)
        {
            Status += " I can make a video of that.";
        }
        AvatarState = "speaking";
        Filed?.Invoke(this, EventArgs.Empty);
        if (SpeakReplies && _host.Settings.Current.AllowSpeak)
        {
            await _host.Speak.SpeakAsync(reply).ConfigureAwait(true);
        }

        AvatarState = "listening";
    }

    private bool CanMakeVideoOfLast() => CanEdit && !string.IsNullOrWhiteSpace(_lastTwinReply);

    [RelayCommand(CanExecute = nameof(CanMakeVideoOfLast))]
    public void MakeVideoOfLast()
    {
        if (!CanEdit)
        {
            Status = "Heir sitting cannot make a new video.";
            return;
        }

        if (string.IsNullOrWhiteSpace(_lastTwinReply))
        {
            Status = "Ask something first, then make a video of the answer.";
            return;
        }

        if (!VideoIntent.TryParse("make a video of that", out var intent))
        {
            return;
        }

        Lines.Add(new ChatLine("work", "Opening Video studio with that answer. This does not file a memory."));
        Status = intent.DoneLine;
        VideoStudioRequested?.Invoke(this, intent);
    }

    private async Task<bool> TryPhoneAsync(string text)
    {
        if (Phone is not null)
        {
            await Phone.EnsureLoadedAsync().ConfigureAwait(true);
        }

        var contacts = Phone?.Contacts;
        if (!PhoneIntent.TryParse(text, contacts, out var intent))
        {
            return false;
        }

        if (!CanEdit)
        {
            ClearNow();
            var heir = "Heir sitting cannot place a call as the Twin.";
            Lines.Add(new ChatLine("work", heir));
            Status = heir;
            AvatarState = "listening";
            return true;
        }

        if (!intent.Resolved)
        {
            ClearNow();
            Lines.Add(new ChatLine("work", intent.Summary));
            Status = intent.Summary;
            AvatarState = "listening";
            return true;
        }

        _pendingCall = intent;
        HasPending = true;
        PendingSummary = intent.Summary;
        ClearNow();
        SetNow("Waiting for Confirm: " + intent.Summary);
        Lines.Add(new ChatLine(
            "work",
            "I need Confirm before I place this call: " + intent.Summary
                + " Confirm is in this document. Do not run leaves it unplaced."));
        Status = "Waiting for Confirm in this document.";
        AvatarState = "listening";
        return true;
    }

    private async Task<bool> TryVideoStudioAsync(string text, CancellationToken cancellationToken)
    {
        if (!VideoIntent.TryParse(text, out var intent))
        {
            return false;
        }

        if (!CanEdit && intent.Action == "film")
        {
            ClearNow();
            var heir = "Heir sitting cannot make a new video. Play what was already filed in Video studio.";
            Lines.Add(new ChatLine("work", heir));
            Status = heir;
            AvatarState = "listening";
            VideoStudioRequested?.Invoke(this, VideoIntent.TryParse("open video studio", out var open) ? open : intent);
            return true;
        }

        if (intent.UseLastReply && string.IsNullOrWhiteSpace(_lastTwinReply))
        {
            ClearNow();
            var miss = "Ask something first, then say make a video of that.";
            Lines.Add(new ChatLine("work", miss));
            Status = miss;
            AvatarState = "listening";
            return true;
        }

        SetNow(intent.OpeningLine);
        Status = intent.OpeningLine;
        try
        {
            await Task.Delay(280, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            ClearNow();
            Status = "Stopped.";
            AvatarState = "listening";
            return true;
        }

        ClearNow();
        Lines.Add(new ChatLine("work", intent.DoneLine + " This does not file a memory."));
        Status = intent.DoneLine;
        AvatarState = "listening";
        VideoStudioRequested?.Invoke(this, intent);
        return true;
    }

    private async Task<bool> TryOwnerBrowseAsync(string text, CancellationToken cancellationToken)
    {
        if (!WebIntent.TryParse(text, out var intent) || WebIntent.NeedsPageControl(text))
        {
            return false;
        }

        if (!CanEdit)
        {
            ClearNow();
            var heir = "Heir mode. This sitting cannot open the browser. That stays with the owner on Assist.";
            Lines.Add(new ChatLine("work", heir));
            Status = heir;
            AvatarState = "listening";
            return true;
        }

        if (!_host.Settings.Current.AllowPcControl)
        {
            ClearNow();
            var off = "Opening the browser is Assist’s job, and Use this PC is off. Turn it on in Abilities.";
            Lines.Add(new ChatLine("work", off));
            Status = off;
            AvatarState = "listening";
            return true;
        }

        var showOpening = !string.Equals(intent.OpeningLine, intent.WorkingLine, StringComparison.Ordinal);
        if (showOpening)
        {
            SetNow(intent.OpeningLine);
            Status = intent.OpeningLine;
            try
            {
                await Task.Delay(400, cancellationToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                ClearNow();
                Status = "Stopped.";
                AvatarState = "listening";
                return true;
            }
        }

        SetNow(intent.WorkingLine);
        Status = intent.WorkingLine;
        var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["action"] = intent.Action,
            ["url"] = intent.Url,
            ["label"] = intent.Label,
        };
        if (!string.IsNullOrWhiteSpace(intent.Query))
        {
            args["query"] = intent.Query;
        }

        var result = await _host.Pc.RunAsync("browse", args, cancellationToken).ConfigureAwait(true);
        ClearNow();
        var fact = result.Ok ? intent.DoneLine : PolishedTwinFail(intent.FailLine, result.Detail);
        Lines.Add(new ChatLine("work", fact));
        Status = result.Ok ? intent.DoneLine : fact;
        AvatarState = "listening";
        if (SpeakReplies && _host.Settings.Current.AllowSpeak)
        {
            await _host.Speak.SpeakAsync(fact).ConfigureAwait(true);
        }

        return true;
    }

    private static string PolishedTwinFail(string failLine, string detail)
    {
        if (detail.Contains("Use this PC is off", StringComparison.OrdinalIgnoreCase)
            || detail.Contains("Heir mode", StringComparison.OrdinalIgnoreCase))
        {
            return detail;
        }

        return string.IsNullOrWhiteSpace(failLine) ? detail : failLine;
    }

    private static string QuoteFiled(IReadOnlyList<TwinPassage> cites) =>
        "From what you filed:\n\n" + string.Join("\n\n", cites.Select(c => c.Text.Trim()));

    [RelayCommand]
    public void FileSitting()
    {
        if (!CanEdit)
        {
            Status = "Heir mode. The vault is locked.";
            return;
        }

        var turns = Lines.Where(l => l.Role == "you").Select(l => l.Text.Trim()).Where(t => t.Length > 0).ToList();
        if (turns.Count == 0)
        {
            Status = "Nothing in this sitting to file.";
            return;
        }

        _lastFiled = _host.Vault.AddCapture("journal", string.Join("\n\n", turns), "sitting");
        Status = _lastFiled > 0
            ? "Filed this sitting as a journal. Undo file takes it back."
            : "The vault did not take that file.";
        Filed?.Invoke(this, EventArgs.Empty);
    }

    private async Task FireMatchingSkillsAsync(string text)
    {
        if (!CanEdit)
        {
            return;
        }

        foreach (var skill in _host.Vault.Skills())
        {
            if (!skill.Enabled || string.IsNullOrWhiteSpace(skill.Triggers) || string.IsNullOrWhiteSpace(skill.Url))
            {
                continue;
            }

            var hit = skill.Triggers
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(trigger => trigger.Length > 0 && text.Contains(trigger, StringComparison.OrdinalIgnoreCase));
            if (!hit)
            {
                continue;
            }

            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
                await http.PostAsync(skill.Url, new StringContent("{\"source\":\"heirloom\",\"text\":" + System.Text.Json.JsonSerializer.Serialize(text) + "}")).ConfigureAwait(true);
            }
            catch
            {
                // Skill miss is not a vault miss — keep talking.
            }
        }
    }

    [RelayCommand]
    public void UndoLastFile()
    {
        if (!_host.CanEdit)
        {
            Status = "Heir mode. The vault is locked.";
            return;
        }

        if (_lastFiled <= 0 || !_host.Vault.DeleteCapture(_lastFiled))
        {
            Status = "Nothing to take back.";
            return;
        }

        _lastFiled = 0;
        Status = "Took back the last filed sentence. Say New if the chat should forget it too.";
        Filed?.Invoke(this, EventArgs.Empty);
    }

    private async Task<JsonElement?> AskTwinAsync(
        string text,
        bool grounded,
        string audience,
        TwinPack pack,
        CancellationToken cancellationToken)
    {
        using var cloudTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cloudTimeout.CancelAfter(ChatWait.BoxReply);
        return await _host.Api.PostAsync(
            "/desktop/chat",
            new { text, mode = "twin", grounded, persona = Persona, audience, twin_pack = pack.ToWire(), timezone = Heirloom.BoxCore.LocalZone.Iana() },
            cloudTimeout.Token).ConfigureAwait(true);
    }

    private async Task ShowLoadingHintAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(ChatWait.ShowLoadingAfter, cancellationToken).ConfigureAwait(true);
            Status = TwinFailure.ModelLoading;
            SetNow(TwinFailure.ModelLoading);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private string TwinSilence()
    {
        var local = _host.Ollama.LastError;
        var cloud = _host.Api.LastFailure;
        if (!string.IsNullOrWhiteSpace(local) && !string.IsNullOrWhiteSpace(cloud))
        {
            return local + " Cloud: " + cloud + " File the fact, or provision Models on this PC.";
        }

        if (!string.IsNullOrWhiteSpace(local))
        {
            return local + " File the fact, or provision Models on this PC.";
        }

        if (!string.IsNullOrWhiteSpace(cloud))
        {
            return cloud + " File the fact, or provision Models on this PC.";
        }

        return "No local model and no cloud reply. File the fact, or provision Models on this PC.";
    }

    private string VoiceMiss(string whisperMiss)
    {
        if (!string.IsNullOrWhiteSpace(whisperMiss) && string.IsNullOrWhiteSpace(_host.Api.LastFailure))
        {
            return whisperMiss + " Cloud speech-to-text also returned nothing.";
        }

        if (!string.IsNullOrWhiteSpace(whisperMiss))
        {
            return whisperMiss + " Cloud: " + _host.Api.LastFailure;
        }

        if (!string.IsNullOrWhiteSpace(_host.Api.LastFailure))
        {
            return "Local speech-to-text heard nothing. Cloud: " + _host.Api.LastFailure;
        }

        return "No speech in that hold. Watch the gold bar move, then release.";
    }

    private void SetNow(string text)
    {
        for (var i = Lines.Count - 1; i >= 0; i--)
        {
            if (Lines[i].Role == "now")
            {
                Lines.RemoveAt(i);
                break;
            }
        }

        Lines.Add(new ChatLine("now", text));
    }

    private void ClearNow()
    {
        for (var i = Lines.Count - 1; i >= 0; i--)
        {
            if (Lines[i].Role == "now")
            {
                Lines.RemoveAt(i);
                break;
            }
        }
    }

    private void OnLevel(object? sender, float peak) => UiDispatch.Post(() => Level = peak);
}
