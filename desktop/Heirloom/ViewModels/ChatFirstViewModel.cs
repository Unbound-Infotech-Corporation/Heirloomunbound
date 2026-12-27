using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Heirloom.Services;
using Microsoft.UI.Xaml;

namespace Heirloom.ViewModels;

public partial class ChatFirstViewModel : ObservableObject
{
    private readonly AppHost _host;

    public ChatFirstViewModel(AppHost host)
    {
        _host = host;
        WorkstationMode = host.Settings.Current.WorkstationMode;
        GrokBotOptIn = host.Settings.Current.GrokBotOptIn;
        CursorBridgeOptIn = host.Settings.Current.CursorBridgeOptIn;
        ByoAiOptIn = host.Settings.Current.ByoAiOptIn;
        _hydratingByo = true;
        ByoAiModel = host.Settings.Current.ByoAiModel;
        ByoAiBaseUrl = host.Settings.Current.ByoAiBaseUrl;
        ByoAiProvider = host.Settings.Current.ByoAiProvider;
        _hydratingByo = false;
        ShareScreenOptIn = host.Settings.Current.ShareScreenOptIn;
        RefreshByoHint();
        Hardware = ModelTiers.EstimateLocal(
            ModelTiers.WantsDedicatedTier(host.Settings.Current.MachineRole, host.Settings.Current.DedicatedConsent),
            probeGpu: false);
        RecommendedTier = ModelTiers.Recommend(Hardware);
        ModelGuide = ModelTiers.TwinGuide(Hardware);
        CursorStatus = ExternalBridgeCore.DetectCursor().Detail;
        GrokBotStatus = GrokBotOptIn
            ? "Grok Bot is opted in. I still prepare a local note and wait for you to open Grok Bot. Free tier first."
            : "Grok Bot stays off until you opt in. Free tier first. Paid only if you choose to upgrade.";
        RefreshChrome();
        HardwareReady = RefreshHardwareAsync();
    }

    public Task HardwareReady { get; }

    public IReadOnlyList<CapabilityGroup> Groups => ChatFirstCore.Groups;
    public IReadOnlyList<ByoProviderChoice> ByoProviders => ByoAiCore.ProviderChoices;
    public HardwareEstimate Hardware { get; private set; }
    public ModelTier RecommendedTier { get; private set; }
    public string SittingGoal { get; set; } = "";
    public string LastTwinNote { get; set; } = "";
    public string LastUserText { get; set; } = "";
    public string ByoPrompt { get; set; } = "";

    public event EventHandler<ChatFirstRoute>? RouteApplied;
    public event EventHandler<string>? DocumentRequested;
    public event EventHandler<bool>? WorkstationChanged;

    [ObservableProperty] private bool _workstationMode;
    [ObservableProperty] private bool _grokBotOptIn;
    [ObservableProperty] private bool _cursorBridgeOptIn;
    [ObservableProperty] private bool _byoAiOptIn;
    [ObservableProperty] private string _byoAiProvider = "";
    [ObservableProperty] private string _byoAiModel = "";
    [ObservableProperty] private string _byoAiBaseUrl = "";
    [ObservableProperty] private string _byoAiKeyDraft = "";
    [ObservableProperty] private string _byoAiHint = "No key stored.";
    [ObservableProperty] private string _byoTestStatus = "";
    [ObservableProperty] private bool _byoTestConfirmOpen;
    [ObservableProperty] private string _grokBotStatus = "Grok Bot stays off until you opt in. Free tier first. Paid only if you choose to upgrade.";
    [ObservableProperty] private bool _shareScreenOptIn;
    [ObservableProperty] private bool _sharingScreen;
    [ObservableProperty] private bool _capabilitiesOpen;
    [ObservableProperty] private bool _cardOpen;
    [ObservableProperty] private bool _confirmOpen;
    [ObservableProperty] private string _cardTitle = "";
    [ObservableProperty] private string _cardLead = "";
    [ObservableProperty] private string _cardSteps = "";
    [ObservableProperty] private string _cardAction = "Continue with Twin";
    [ObservableProperty] private string _confirmPrompt = "";
    [ObservableProperty] private string _modelGuide = "";
    [ObservableProperty] private string _cursorStatus = "";
    [ObservableProperty] private string _headerLine = "Speaking As You";
    [ObservableProperty] private string _focusedDocumentId = "";
    [ObservableProperty] private int _cardStep;
    private ChatFirstRoute? _active;
    private bool _grokConfirmedThisTurn;
    private bool _byoConfirmedThisTurn;
    private bool _shareConfirmed;
    private bool _hydratingByo;
    private int _byoTestGeneration;

    public Visibility ChatFirstVis => WorkstationMode || !string.IsNullOrWhiteSpace(FocusedDocumentId)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public Visibility WorkstationVis => WorkstationMode ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ChatMenuVis => WorkstationMode ? Visibility.Collapsed : Visibility.Visible;
    public Visibility FocusedDocVis => !WorkstationMode && !string.IsNullOrWhiteSpace(FocusedDocumentId)
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility CardVis => CardOpen ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ConfirmVis => ConfirmOpen ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CapabilitiesVis => CapabilitiesOpen ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SharingVis => SharingScreen ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ByoTestConfirmVis => ByoTestConfirmOpen ? Visibility.Visible : Visibility.Collapsed;
    public string SharingLabel => ShareScreenCore.Indicator(SharingScreen).Label;
    public bool CanUseWorkstation => _host.CanEdit;
    public bool MayLeaveLocalTwin => ExternalBridgeCore.MayLeaveLocalTwin(GrokBotOptIn, _grokConfirmedThisTurn);
    public bool MayAskByoAi => ByoAiCore.MayLeaveLocalTwin(ByoAiOptIn, _byoConfirmedThisTurn, ByoConfigured);
    public bool MayCaptureScreen => ShareScreenCore.MayCapture(SharingScreen, _shareConfirmed);
    public bool ByoConfigured => !string.IsNullOrWhiteSpace(ReadByoKey());

    partial void OnWorkstationModeChanged(bool value)
    {
        _host.Settings.Current.WorkstationMode = value;
        _host.Settings.Save();
        RefreshChrome();
        WorkstationChanged?.Invoke(this, value);
    }

    partial void OnFocusedDocumentIdChanged(string value) => RefreshChrome();
    partial void OnCardOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(CardVis));
        OnPropertyChanged(nameof(GuidedOverlayVis));
    }

    partial void OnConfirmOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ConfirmVis));
        OnPropertyChanged(nameof(GuidedOverlayVis));
    }
    partial void OnCapabilitiesOpenChanged(bool value) => OnPropertyChanged(nameof(CapabilitiesVis));

    partial void OnGrokBotOptInChanged(bool value)
    {
        _host.Settings.Current.GrokBotOptIn = value;
        _host.Settings.Save();
        if (!value)
        {
            _grokConfirmedThisTurn = false;
        }

        GrokBotStatus = value
            ? "Grok Bot is opted in. I still prepare a local note and wait for you to open Grok Bot. Free tier first."
            : "Grok Bot stays off until you opt in. Free tier first. Paid only if you choose to upgrade.";
    }

    partial void OnCursorBridgeOptInChanged(bool value)
    {
        _host.Settings.Current.CursorBridgeOptIn = value;
        _host.Settings.Save();
    }

    partial void OnByoAiOptInChanged(bool value)
    {
        _host.Settings.Current.ByoAiOptIn = value;
        _host.Settings.Save();
        if (!value)
        {
            _byoConfirmedThisTurn = false;
        }
    }

    partial void OnByoAiProviderChanged(string value)
    {
        _host.Settings.Current.ByoAiProvider = value ?? "";
        if (!_hydratingByo && !string.IsNullOrWhiteSpace(value))
        {
            try
            {
                var chosen = ByoAiCore.NormalizeProvider(value);
                ByoAiModel = ByoAiCore.ResolveModel(chosen, ByoAiModel);
            }
            catch (ArgumentOutOfRangeException)
            {
                // Keep the typed provider until it is a known name.
            }
        }

        if (!_hydratingByo)
        {
            _host.Settings.Save();
        }

        RefreshByoHint();
    }

    partial void OnByoAiModelChanged(string value)
    {
        _host.Settings.Current.ByoAiModel = value ?? "";
        _host.Settings.Save();
    }

    partial void OnByoAiBaseUrlChanged(string value)
    {
        _host.Settings.Current.ByoAiBaseUrl = value ?? "";
        _host.Settings.Save();
    }

    partial void OnShareScreenOptInChanged(bool value)
    {
        _host.Settings.Current.ShareScreenOptIn = value;
        _host.Settings.Save();
        if (!value)
        {
            StopSharing();
        }
    }

    partial void OnSharingScreenChanged(bool value)
    {
        OnPropertyChanged(nameof(SharingVis));
        OnPropertyChanged(nameof(SharingLabel));
        OnPropertyChanged(nameof(MayCaptureScreen));
    }

    partial void OnByoTestConfirmOpenChanged(bool value) => OnPropertyChanged(nameof(ByoTestConfirmVis));

    public ChatFirstRoute? TryRoute(string text) => ChatFirstCore.TryRoute(text);

    public void ApplyMenu(string capabilityId)
    {
        var route = ChatFirstCore.FromMenu(capabilityId);
        if (string.IsNullOrWhiteSpace(SittingGoal) || ChatFirstCore.TryRoute(SittingGoal) is not null)
        {
            SittingGoal = string.IsNullOrWhiteSpace(LastTwinNote) ? "the task we just discussed" : LastTwinNote;
        }

        if (route.Kind == ChatFirstCore.KindByoAi)
        {
            ByoPrompt = "";
        }

        ApplyRoute(route);
    }

    public void ApplyRoute(ChatFirstRoute route)
    {
        if (IsOwnerOnly(route) && !_host.CanEdit)
        {
            _active = route;
            CapabilitiesOpen = false;
            ConfirmOpen = false;
            CardOpen = true;
            CardTitle = TitleFor(route);
            CardLead = "That stays with the owner. I can still sit with you and answer from what was filed.";
            CardSteps = "";
            CardAction = "Stay with Twin";
            RouteApplied?.Invoke(this, route);
            return;
        }

        _active = route;
        CapabilitiesOpen = false;
        CardStep = -1;
        CardTitle = TitleFor(route);
        CardLead = route.TwinLead;
        CardSteps = StepsFor(route);
        CardAction = route.DocumentId is null ? "Stay with Twin" : "Open this step";
        CardOpen = true;
        ConfirmOpen = false;
        _grokConfirmedThisTurn = false;
        _byoConfirmedThisTurn = false;

        if (route.Kind == ChatFirstCore.KindShareScreen
            && (ShareScreenCore.IsStopRequest(LastUserText) || SharingScreen && ShareScreenCore.IsStopRequest(route.TwinLead)))
        {
            StopSharing();
            ConfirmOpen = false;
            CardOpen = true;
            CardLead = "Stopped sharing. I cannot see this screen.";
            RouteApplied?.Invoke(this, route);
            return;
        }

        if (route.NeedsConfirm)
        {
            ConfirmOpen = true;
            ConfirmPrompt = route.Kind switch
            {
                ChatFirstCore.KindGrokBot => ExternalBridgeCore.PlanGrokConnect(GrokBotOptIn, confirmed: false).ConfirmPrompt,
                ChatFirstCore.KindByoAi => ByoAiCore.Plan(ByoAiOptIn, confirmed: false, ByoConfigured).ConfirmPrompt,
                ChatFirstCore.KindShareScreen => ShareScreenCore.PlanStart(allowed: true, confirmed: false).ConfirmPrompt,
                _ => "Prepare a Cursor handoff folder? Nothing is opened until you confirm.",
            };
        }

        RouteApplied?.Invoke(this, route);
    }

    public void FocusDocument(string id)
    {
        FocusedDocumentId = id ?? "";
    }

    public bool CanOpenDocument(string id)
    {
        if (_host.CanEdit)
        {
            return true;
        }

        return id is not ("assistant" or "setup" or "home" or "writing" or "code" or "caretaker" or "style");
    }

    [RelayCommand]
    public void ToggleCapabilities() => CapabilitiesOpen = !CapabilitiesOpen;

    [RelayCommand]
    public void PickCapability(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        ApplyMenu(id);
    }

    [RelayCommand]
    public void ToggleWorkstation()
    {
        if (!_host.CanEdit)
        {
            return;
        }

        WorkstationMode = !WorkstationMode;
        FocusedDocumentId = "";
    }

    [RelayCommand]
    public void OpenSettings()
    {
        TryFocusAndOpen("settings");
    }

    [RelayCommand]
    public void OpenModels()
    {
        TryFocusAndOpen("models");
    }

    [RelayCommand]
    public void OpenBackup()
    {
        if (!_host.CanEdit)
        {
            CardOpen = true;
            CardTitle = "Backup";
            CardLead = "Backup stays with the owner.";
            CardSteps = "";
            FocusedDocumentId = "";
            return;
        }

        TryFocusAndOpen("setup");
    }

    [RelayCommand]
    public void BackToConversation()
    {
        FocusedDocumentId = "";
        CardOpen = false;
        ConfirmOpen = false;
    }

    public void ClearFocus()
    {
        FocusedDocumentId = "";
    }

    public void DismissGuidance()
    {
        CardOpen = false;
        ConfirmOpen = false;
        CapabilitiesOpen = false;
    }

    public void CaptureSittingContext(IEnumerable<ChatLine> lines, string lastTwinNote, ChatFirstRoute route)
    {
        LastTwinNote = lastTwinNote ?? "";
        var you = lines.Where(line => line.Role == "you").Select(line => line.Text).Where(text => !string.IsNullOrWhiteSpace(text)).ToList();
        var latest = you.LastOrDefault() ?? "";
        LastUserText = latest;
        if (route.Kind == ChatFirstCore.KindByoAi)
        {
            ByoPrompt = ByoAiCore.IsBareCue(latest) ? "" : latest;
        }
        if (ChatFirstCore.TryRoute(latest) is not null)
        {
            SittingGoal = you.Count >= 2
                ? you[^2]
                : string.IsNullOrWhiteSpace(LastTwinNote) ? "the task we just discussed" : LastTwinNote;
            return;
        }

        SittingGoal = string.IsNullOrWhiteSpace(latest) ? route.Cue : latest;
    }

    [RelayCommand]
    public void ContinueCard()
    {
        if (_active is null || ConfirmOpen)
        {
            return;
        }

        if (IsOwnerOnly(_active) && !_host.CanEdit)
        {
            CardLead = "That stays with the owner. I can still sit with you and answer from what was filed.";
            return;
        }

        var item = ChatFirstCore.ById(_active.CapabilityId);
        if (item is not null && CardStep < item.Steps.Count - 1)
        {
            CardStep++;
            CardLead = item.Steps[CardStep];
            return;
        }

        if (_active.Kind == ChatFirstCore.KindWorkstation && _host.CanEdit)
        {
            WorkstationMode = true;
            CardOpen = false;
            return;
        }

        if (!string.IsNullOrWhiteSpace(_active.DocumentId))
        {
            CardOpen = false;
            TryFocusAndOpen(_active.DocumentId);
        }
    }

    [RelayCommand]
    public void ConfirmBridge()
    {
        if (_active is null)
        {
            ConfirmOpen = false;
            return;
        }

        if (!_host.CanEdit)
        {
            ConfirmOpen = false;
            CardLead = "That stays with the owner. Nothing left this local Twin.";
            CardOpen = true;
            return;
        }

        ConfirmOpen = false;
        if (_active.Kind == ChatFirstCore.KindGrokBot)
        {
            if (!GrokBotOptIn)
            {
                GrokBotOptIn = true;
            }

            _grokConfirmedThisTurn = true;
            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "HeirloomUnbound",
                "workstation");
            var goal = string.IsNullOrWhiteSpace(SittingGoal)
                ? "Owner asked the Twin to prepare a Grok Bot note."
                : SittingGoal;
            var handoff = ExternalBridgeCore.WriteGrokHandoff(root, goal, LastTwinNote);
            CardLead = handoff.TwinLead + " Folder: " + handoff.Folder;
            GrokBotStatus = "A Grok Bot note is ready on this computer. Open Grok Bot when you want to paste it.";
            CardOpen = true;
            return;
        }

        if (_active.Kind == ChatFirstCore.KindCursor)
        {
            if (!CursorBridgeOptIn)
            {
                CursorBridgeOptIn = true;
            }

            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "HeirloomUnbound",
                "workstation");
            var detect = ExternalBridgeCore.DetectCursor();
            CursorStatus = detect.Detail;
            var goal = string.IsNullOrWhiteSpace(SittingGoal)
                ? "Owner asked the Twin to prepare a Cursor handoff."
                : SittingGoal;
            var handoff = ExternalBridgeCore.WriteHandoff(root, goal, LastTwinNote);
            CardLead = handoff.TwinLead + " Folder: " + handoff.Folder;
            CardOpen = true;
            return;
        }

        if (_active.Kind == ChatFirstCore.KindByoAi)
        {
            if (!ByoAiOptIn)
            {
                ByoAiOptIn = true;
            }

            var plan = ByoAiCore.Plan(true, confirmed: true, ByoConfigured);
            if (!plan.MayLeaveLocalTwin)
            {
                CardLead = plan.TwinLead;
                CardOpen = true;
                return;
            }

            if (string.IsNullOrWhiteSpace(ByoPrompt) || ByoAiCore.IsBareCue(ByoPrompt))
            {
                CardLead = "Type the question you want the other AI to see, then ask again. Nothing left this local Twin.";
                CardOpen = true;
                return;
            }

            _byoConfirmedThisTurn = true;
            CardLead = plan.TwinLead;
            CardOpen = true;
            ByoAskRequested?.Invoke(this, ByoPrompt);
            return;
        }

        if (_active.Kind == ChatFirstCore.KindShareScreen)
        {
            ShareScreenOptIn = true;
            _shareConfirmed = true;
            SharingScreen = true;
            var plan = ShareScreenCore.PlanStart(true, true);
            CardLead = plan.TwinLead;
            CardOpen = true;
        }
    }

    [RelayCommand]
    public void DeclineBridge()
    {
        ConfirmOpen = false;
        _grokConfirmedThisTurn = false;
        _byoConfirmedThisTurn = false;
        CardLead = "Cancelled. Nothing left this local Twin.";
        CardOpen = true;
    }

    public event EventHandler<string>? ByoAskRequested;

    [RelayCommand]
    public void StopSharing()
    {
        SharingScreen = false;
        _shareConfirmed = false;
        CardLead = "Stopped sharing. I cannot see this screen.";
    }

    [RelayCommand]
    public void SaveByoKey()
    {
        var provider = string.IsNullOrWhiteSpace(ByoAiProvider) ? "openai" : ByoAiProvider;
        try
        {
            var name = ByoAiCore.NormalizeProvider(provider);
            if (string.IsNullOrWhiteSpace(ByoAiKeyDraft))
            {
                CardLead = "Paste a key before saving. Remove key is the way to clear a stored key.";
                CardOpen = true;
                return;
            }

            _host.Credentials.SaveByoKey(name, ByoAiKeyDraft);
            ByoAiKeyDraft = "";
            RefreshByoHint();
            _byoTestGeneration++;
            ByoTestConfirmOpen = false;
            ByoTestStatus = "Key stored in Credential Locker. The Twin still asks before anything leaves.";
        }
        catch (Exception)
        {
            ByoTestStatus = "Could not store that key. Try again, or paste it once more.";
        }
    }

    [RelayCommand]
    public void TestByoKey()
    {
        RefreshByoHint();
        _byoTestGeneration++;
        ByoTestConfirmOpen = false;
        if (!ByoAiOptIn)
        {
            ByoTestStatus = "Turn on Bring Your Own AI first. A test sends a tiny check to that provider.";
            return;
        }

        if (string.IsNullOrWhiteSpace(ReadByoKey()))
        {
            ByoTestStatus = "No key stored for that provider.";
            return;
        }

        ByoTestConfirmOpen = true;
        ByoTestStatus = "Confirm this tiny connection check. A tiny check leaves this computer. Your local Twin stays private and in charge.";
    }

    [RelayCommand]
    public async Task ConfirmByoTestAsync()
    {
        var generation = ++_byoTestGeneration;
        ByoTestConfirmOpen = false;
        var key = ReadByoKey();
        if (!ByoAiOptIn || string.IsNullOrWhiteSpace(key))
        {
            ByoTestStatus = "Turn on Bring Your Own AI and save a key before testing.";
            return;
        }

        ByoTestStatus = "Testing the connection…";
        try
        {
            var provider = string.IsNullOrWhiteSpace(ByoAiProvider) ? "openai" : ByoAiProvider;
            var request = ByoAiCore.FormatRequest(
                provider,
                ByoAiCore.TestPrompt,
                key,
                ByoAiCore.ResolveModel(provider, ByoAiModel),
                ByoAiCore.ResolveBaseUrl(provider, ByoAiBaseUrl));
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            using var message = new HttpRequestMessage(HttpMethod.Post, request.Url)
            {
                Content = new StringContent(request.BodyJson, System.Text.Encoding.UTF8, "application/json"),
            };
            foreach (var header in request.Headers)
            {
                if (header.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                message.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            using var response = await http.SendAsync(message).ConfigureAwait(true);
            if (generation != _byoTestGeneration)
            {
                return;
            }

            if (!response.IsSuccessStatusCode)
            {
                ByoTestStatus = ByoAiCore.HumanHttpStatus((int)response.StatusCode);
                return;
            }

            ByoTestStatus = ByoAiCore.TestOk;
        }
        catch (Exception ex)
        {
            if (generation != _byoTestGeneration)
            {
                return;
            }

            ByoTestStatus = ByoAiCore.HumanFault(ex.Message, key);
        }
    }

    [RelayCommand]
    public void DeclineByoTest()
    {
        _byoTestGeneration++;
        ByoTestConfirmOpen = false;
        ByoTestStatus = "Cancelled. Nothing left this local Twin.";
    }

    [RelayCommand]
    public void RemoveByoKey()
    {
        var provider = string.IsNullOrWhiteSpace(ByoAiProvider) ? "openai" : ByoAiProvider;
        try
        {
            _host.Credentials.SaveByoKey(ByoAiCore.NormalizeProvider(provider), null);
            RefreshByoHint();
            _byoTestGeneration++;
            ByoTestConfirmOpen = false;
            ByoTestStatus = "Key removed. Nothing left this local Twin.";
        }
        catch
        {
            ByoAiHint = "No key stored.";
        }
    }

    public void RefreshByoHint()
    {
        var key = ReadByoKey();
        ByoAiHint = string.IsNullOrWhiteSpace(key) ? "No key stored." : "Configured · " + ByoAiCore.MaskHint(key);
        OnPropertyChanged(nameof(ByoConfigured));
    }

    public string? ReadByoKey()
    {
        try
        {
            var provider = string.IsNullOrWhiteSpace(ByoAiProvider) ? "" : ByoAiCore.NormalizeProvider(ByoAiProvider);
            return string.IsNullOrWhiteSpace(provider) ? null : _host.Credentials.ReadByoKey(provider);
        }
        catch
        {
            return null;
        }
    }

    public void ConsumeByoConfirm()
    {
        _byoConfirmedThisTurn = false;
        OnPropertyChanged(nameof(MayAskByoAi));
    }

    [RelayCommand]
    public void OpenCursorDownload()
    {
        ExternalBridgeCore.TryOpenDownloadPage(ExternalBridgeCore.CursorDownloadUrl);
        CursorStatus = "Opened the official Cursor download page.";
    }

    [RelayCommand]
    public void CheckCursor()
    {
        CursorStatus = ExternalBridgeCore.DetectCursor().Detail;
    }

    [RelayCommand]
    public void OpenGrokBot()
    {
        ExternalBridgeCore.TryOpenDownloadPage(ExternalBridgeCore.GrokBotHomeUrl);
        GrokBotStatus = "Opened Grok Bot. Paste the local note only if you still want that help. Your Twin stays in charge.";
    }

    public void RefreshChrome()
    {
        HeaderLine = WorkstationMode ? "Heirloom Unbound · Workstation" : "Speaking As You";
        OnPropertyChanged(nameof(ChatFirstVis));
        OnPropertyChanged(nameof(WorkstationVis));
        OnPropertyChanged(nameof(ChatMenuVis));
        OnPropertyChanged(nameof(FocusedDocVis));
        OnPropertyChanged(nameof(CardVis));
        OnPropertyChanged(nameof(ConfirmVis));
        OnPropertyChanged(nameof(CapabilitiesVis));
        OnPropertyChanged(nameof(SharingVis));
        OnPropertyChanged(nameof(SharingLabel));
        OnPropertyChanged(nameof(GuidedOverlayVis));
    }

    public Visibility GuidedOverlayVis =>
        CardOpen || ConfirmOpen ? Visibility.Visible : Visibility.Collapsed;

    private async Task RefreshHardwareAsync()
    {
        try
        {
            var dedicated = ModelTiers.WantsDedicatedTier(
                _host.Settings.Current.MachineRole,
                _host.Settings.Current.DedicatedConsent);
            var hardware = await ModelTiers.EnsureLocalAsync(dedicated).ConfigureAwait(true);
            Hardware = hardware;
            RecommendedTier = ModelTiers.Recommend(hardware);
            ModelGuide = ModelTiers.TwinGuide(hardware);
            OnPropertyChanged(nameof(Hardware));
            OnPropertyChanged(nameof(RecommendedTier));
        }
        catch
        {
            // Keep the RAM-only estimate from construction.
        }
    }

    private void TryFocusAndOpen(string id)
    {
        if (!CanOpenDocument(id))
        {
            FocusedDocumentId = "";
            CardOpen = true;
            CardLead = "That stays with the owner.";
            return;
        }

        CardOpen = false;
        ConfirmOpen = false;
        FocusedDocumentId = WorkstationMode ? "" : id;
        DocumentRequested?.Invoke(this, id);
    }

    private static bool IsOwnerOnly(ChatFirstRoute route)
    {
        if (route.Kind is ChatFirstCore.KindBackup or ChatFirstCore.KindWorkstation or ChatFirstCore.KindGrokBot or ChatFirstCore.KindCursor or ChatFirstCore.KindByoAi or ChatFirstCore.KindShareScreen)
        {
            return true;
        }

        return ChatFirstCore.ById(route.CapabilityId)?.OwnerOnly == true;
    }

    private static string TitleFor(ChatFirstRoute route) =>
        ChatFirstCore.ById(route.CapabilityId)?.Label
        ?? route.Kind switch
        {
            ChatFirstCore.KindSettings => "Settings",
            ChatFirstCore.KindModels => "Models & Storage",
            ChatFirstCore.KindBackup => "Backup",
            _ => "Heirloom Unbound",
        };

    private static string StepsFor(ChatFirstRoute route)
    {
        var item = ChatFirstCore.ById(route.CapabilityId);
        return item is null ? route.TwinLead : string.Join("\n", item.Steps.Select((step, i) => $"{i + 1}. {step}"));
    }
}
