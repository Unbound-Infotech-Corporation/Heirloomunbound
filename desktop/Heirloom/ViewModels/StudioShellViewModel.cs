using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Heirloom.BoxCore;
using Heirloom.Services;

namespace Heirloom.ViewModels;

public sealed record DockItem(string Id, string Label, string Glyph, bool IsHeader = false);

public partial class StudioShellViewModel : ObservableObject
{
    private readonly AppHost _host;
    private readonly HashSet<string> _open = new(StringComparer.Ordinal)
    {
        "twin",
    };

    public StudioShellViewModel(AppHost host)
    {
        _host = host;
        Mixer = new MixerViewModel(host);
        Twin = new TwinViewModel(host, Mixer);
        ChatFirst = new ChatFirstViewModel(host);
        Assistant = new AssistantViewModel(host, Mixer);
        Models = new ModelsViewModel(host);
        FirstRun = new FirstRunViewModel(host);
        Archive = new ArchiveViewModel(host);
        Today = new TodayViewModel(host);
        Journal = new JournalViewModel(host);
        Interviewer = new InterviewerViewModel(host);
        Photos = new PhotosViewModel(host);
        Import = new ImportViewModel(host);
        Sources = new SourcesViewModel(host);
        Heirs = new ContinuityViewModel(host);
        SetupReminder = new SetupReminderViewModel(host);
        FirstRun.RequestClose += (_, room) =>
        {
            ShowFirstRun = false;
            if (!string.IsNullOrWhiteSpace(room))
            {
                OpenDocument(room);
                if (room == "letters")
                {
                    Heirs.ApplyFirstGiftPresets();
                }
            }

            _ = SetupReminder.RefreshAsync();
        };
        Personality = new PersonalityViewModel(host);
        Abilities = new AbilitiesViewModel(host);
        Keys = new KeysViewModel(host);
        Avatar = new AvatarViewModel(host);
        Settings = new SettingsViewModel(host);
        Glossary = new GlossaryViewModel();
        KitchenSink = new KitchenSinkViewModel();
        Coach = new VendorCoachViewModel(host);
        SetupReminder.VisibilityChanged += (_, _) => SyncReminderChrome();
        SetupReminder.OpenDocumentRequested += (_, id) => OpenDocumentFromChatFirst(id);
        SyncReminderChrome();
        Skills = new SkillsViewModel(host);
        Library = new LibraryViewModel(host);
        Phone = new PhoneViewModel(host);
        Caretaker = new CaretakerViewModel(host);
        OwnerStyle = new OwnerStyleViewModel(host);
        Twin.Phone = Phone;
        Coach.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VendorCoachViewModel.IsOpen) && !Coach.IsOpen)
            {
                ShowCoach = false;
            }
        };
        host.Poller.CommandExecuted += (_, msg) => UiDispatch.Post(() => StatusLine = msg);
        Twin.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TwinViewModel.Status))
            {
                StatusLine = Twin.Status;
            }
        };
        Assistant.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AssistantViewModel.Status))
            {
                StatusLine = Assistant.Status;
            }
        };
        Twin.Filed += (_, _) => ReloadVaultRooms();
        Twin.VideoStudioRequested += (_, intent) => UiDispatch.Post(() => OpenVideoStudio(intent));
        Twin.ChatFirstRequested += (_, route) => UiDispatch.Post(() =>
        {
            ChatFirst.CaptureSittingContext(Twin.Lines, Twin.LastOfferScript, route);
            ApplyChatFirstRoute(route);
        });
        Twin.ShareScreenStopRequested += (_, _) => UiDispatch.Post(() => ChatFirst.StopSharing());
        Twin.ShareScreenActive = () => ChatFirst.MayCaptureScreen;
        Twin.CaptureScreenNoteAsync = CaptureShareScreenNoteAsync;
        ChatFirst.ByoAskRequested += (_, prompt) => UiDispatch.Post(() => _ = AskByoAsync(prompt));
        ChatFirst.RouteApplied += (_, route) => UiDispatch.Post(() =>
        {
            ChatFirst.CaptureSittingContext(Twin.Lines, Twin.LastOfferScript, route);
            CueTwin(route);
        });
        ChatFirst.DocumentRequested += (_, id) => UiDispatch.Post(() => OpenDocument(id));
        ChatFirst.WorkstationChanged += (_, _) => UiDispatch.Post(() =>
        {
            if (!ChatFirst.WorkstationMode)
            {
                OpenDocument("twin");
            }
        });
        Assistant.VideoStudioRequested += (_, intent) => UiDispatch.Post(() => OpenVideoStudio(intent));
        Settings.Saved += () =>
        {
            Keys.Refresh();
            ReloadVaultRooms();
        };
        host.VaultPathChanged += () => UiDispatch.Post(() =>
        {
            Settings.LibraryPath = host.Settings.Current.LibraryPath;
            FirstRun.LibraryPath = host.Settings.Current.LibraryPath;
            ReloadVaultRooms();
            StatusLine = "Vault is now " + host.Vault.RootPath;
        });
        host.AppModeChanged += () => UiDispatch.Post(() =>
        {
            Twin.ApplyAudience();
            Phone.ApplyAudience();
            Personality.ReloadFacts();
            _ = SetupReminder.RefreshAsync();
        });
        Mixer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MixerViewModel.Status))
            {
                StatusLine = Mixer.Status;
            }
        };
        StatusLine = ProductStamp.Title(host.Version);
        RefreshWindowLine();
    }

    public event EventHandler<string>? DocumentOpened;
    public event EventHandler<string>? DocumentClosed;
    public event EventHandler? LayoutCascadeRequested;
    public event EventHandler? LayoutTileRequested;

    public MixerViewModel Mixer { get; }
    public TwinViewModel Twin { get; }
    public ChatFirstViewModel ChatFirst { get; }
    public AssistantViewModel Assistant { get; }
    public ModelsViewModel Models { get; }
    public FirstRunViewModel FirstRun { get; }
    public ArchiveViewModel Archive { get; }
    public TodayViewModel Today { get; }
    public JournalViewModel Journal { get; }
    public InterviewerViewModel Interviewer { get; }
    public PhotosViewModel Photos { get; }
    public ImportViewModel Import { get; }
    public SourcesViewModel Sources { get; }
    public ContinuityViewModel Heirs { get; }
    public PersonalityViewModel Personality { get; }
    public AbilitiesViewModel Abilities { get; }
    public KeysViewModel Keys { get; }
    public AvatarViewModel Avatar { get; }
    public SettingsViewModel Settings { get; }
    public GlossaryViewModel Glossary { get; }
    public KitchenSinkViewModel KitchenSink { get; }
    public VendorCoachViewModel Coach { get; }
    public SetupReminderViewModel SetupReminder { get; }
    public SkillsViewModel Skills { get; }
    public LibraryViewModel Library { get; }
    public PhoneViewModel Phone { get; }
    public CaretakerViewModel Caretaker { get; }
    public OwnerStyleViewModel OwnerStyle { get; }

    public IReadOnlyList<DockItem> Dock { get; } =
    [
        Head("Sit"),
        new("assistant", "Assist", "\uE99A"),
        new("today", "Today", "\uE706"),
        new("mixer", "Mixer", "\uE767"),
        Head("Twin"),
        new("twin", "Sitting", "\uE8BD"),
        new("caretaker", "Caretaker", "\uE90F"),
        new("style", "Style", "\uE8D4"),
        new("personality", "Portrait", "\uE8D4"),
        new("abilities", "Abilities", "\uE945"),
        new("skills", "Skills", "\uE90F"),
        new("phone", "Phone", "\uE717"),
        new("avatar", "Avatar", "\uE8B8"),
        Head("File"),
        new("archive", "Archive", "\uE8F1"),
        new("journal", "Journal", "\uE70B"),
        new("interviewer", "Interviewer", "\uE8F2"),
        new("photos", "Photos", "\uE91B"),
        new("import", "Import", "\uE8B5"),
        Head("Keep"),
        new("library", "Library", "\uE8A5"),
        new("sources", "Sources", "\uE8B7"),
        Head("Gift"),
        new("heirs", "Heirs", "\uE716"),
        new("letters", "Letters", "\uE715"),
        Head("Studio"),
        new("setup", "Setup", "\uE8FB"),
        new("home", "Home", "\uE80F"),
        new("writing", "Writing", "\uE70F"),
        new("code", "Code", "\uE943"),
        new("models", "Models", "\uE950"),
        new("thismachine", "This PC", "\uE770"),
        new("keys", "Keys", "\uE192"),
        new("settings", "Settings", "\uE713"),
        new("glossary", "Glossary", "\uE82D"),
    ];

    private static DockItem Head(string label) => new("group-" + label.ToLowerInvariant(), label, "", true);

    [ObservableProperty] private string _activeDocumentId = "twin";
    [ObservableProperty] private string _statusLine = "Heirloom";
    [ObservableProperty] private string _windowLine = "";
    [ObservableProperty] private bool _commandPaletteOpen;
    [ObservableProperty] private string _commandQuery = "";
    [ObservableProperty] private bool _showSplash = true;
    [ObservableProperty] private bool _showFirstRun;
    [ObservableProperty] private bool _showCoach;
    [ObservableProperty] private bool _showSetupReminder;

    partial void OnShowFirstRunChanged(bool value) => SyncReminderChrome();
    partial void OnShowSplashChanged(bool value) => SyncReminderChrome();

    private void SyncReminderChrome()
    {
        ShowSetupReminder = SetupReminder.IsVisible && !ShowFirstRun && !ShowSplash && !IsHeirMode;
    }

    public bool IsHeirMode => string.Equals(_host.Settings.Current.AppMode, "heir", StringComparison.OrdinalIgnoreCase);
    public bool IsOpen(string id) => _open.Contains(id);
    public IReadOnlyCollection<string> OpenIds => _open;

    [RelayCommand]
    public void OpenDocument(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || Dock.Any(d => d.Id == id && d.IsHeader))
        {
            return;
        }

        if (!_host.CanEdit && id is "assistant" or "setup" or "home" or "writing" or "code")
        {
            StatusLine = "Heir mode. That stays with the owner.";
            ChatFirst.FocusDocument("");
            return;
        }

        if ((id is "caretaker" or "style") && !_host.CanEdit)
        {
            StatusLine = "Heir mode. That page stays with the owner.";
            return;
        }

        if (!ChatFirst.WorkstationMode && id != "twin")
        {
            ChatFirst.DismissGuidance();
            ChatFirst.FocusDocument(id);
        }
        else if (!ChatFirst.WorkstationMode && id == "twin")
        {
            ChatFirst.ClearFocus();
        }

        _open.Add(id);
        ActiveDocumentId = id;
        StudioHelp.SetDocument(id);
        switch (id)
        {
            case "archive":
                Archive.Reload();
                break;
            case "library":
                Library.Reload();
                break;
            case "journal":
                Journal.Reload();
                break;
            case "photos":
                Photos.Reload();
                _ = SetupReminder.RefreshAsync();
                break;
            case "skills":
                Skills.Reload();
                break;
            case "phone":
                _ = Phone.ReloadAsync();
                break;
            case "caretaker":
                _ = Caretaker.RefreshAsync();
                break;
            case "style":
                _ = OwnerStyle.LoadAsync();
                break;
            case "heirs":
            case "letters":
                Heirs.Reload();
                break;
            case "keys":
                Keys.Refresh();
                _ = SetupReminder.RefreshAsync();
                break;
            case "avatar":
                Avatar.Reload();
                _ = SetupReminder.RefreshAsync();
                break;
            case "models":
            case "thismachine":
                _ = Models.RefreshAsync();
                break;
            case "setup":
            case "home":
            case "writing":
            case "code":
                break;
            case "today":
                _ = Today.LoadAsync();
                break;
        }

        StatusLine = id switch
        {
            "assistant" => "Assist  ·  work on this PC",
            "setup" => "Setup  ·  get this PC ready",
            "home" => "Home  ·  lights and heat",
            "writing" => "Writing  ·  spelling and the dictionary",
            "code" => "Code  ·  local coder",
            "twin" => "Twin  ·  grounded conversation",
            "caretaker" => "Caretaker  ·  box and companion",
            "style" => "Style  ·  how you talk",
            "mixer" => "Mixer  ·  Heirloom WASAPI session",
            "models" => "Models  ·  local brain",
            "interviewer" => "Interviewer  ·  chapters, not chat",
            "archive" => "Archive  ·  retrieval",
            "heirs" => "Heirs  ·  consent and lock",
            "letters" => "Sealed letters",
            "skills" => "Skills  ·  webhooks",
            "phone" => "Phone  ·  family line",
            "library" => "Library  ·  this PC vault",
            "glossary" => "Glossary  ·  words this studio uses",
            "kitchensink" => "Control language  ·  Ferrari kit",
            _ => char.ToUpper(id[0]) + id[1..],
        };
        RefreshWindowLine();
        DocumentOpened?.Invoke(this, id);
    }

    private void ReloadVaultRooms()
    {
        Archive.Reload();
        Journal.Reload();
        Library.Reload();
        Photos.Reload();
        Heirs.Reload();
        Skills.Reload();
        _ = Today.LoadAsync();
    }

    [RelayCommand]
    public void CloseDocument(string id)
    {
        _open.Remove(id);
        if (ActiveDocumentId == id)
        {
            ActiveDocumentId = _open.LastOrDefault() ?? (_host.CanEdit ? "assistant" : "twin");
        }

        RefreshWindowLine();
        DocumentClosed?.Invoke(this, id);
    }

    [RelayCommand]
    public void CloseAll()
    {
        foreach (var id in _open.ToArray())
        {
            CloseDocument(id);
        }

        OpenDocument(_host.CanEdit ? "assistant" : "twin");
    }

    [RelayCommand]
    public void CascadeWindows() => LayoutCascadeRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void TileWindows() => LayoutTileRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void CycleWindows()
    {
        var list = _open.ToList();
        if (list.Count == 0)
        {
            OpenDocument(_host.CanEdit ? "assistant" : "twin");
            return;
        }

        var i = list.IndexOf(ActiveDocumentId);
        OpenDocument(list[(i + 1) % list.Count]);
    }

    [RelayCommand]
    public void TogglePalette()
    {
        CommandPaletteOpen = !CommandPaletteOpen;
        if (CommandPaletteOpen)
        {
            CommandQuery = "";
        }
    }

    [RelayCommand]
    public async Task RunPaletteAsync()
    {
        var q = CommandQuery.Trim().ToLowerInvariant();
        CommandPaletteOpen = false;
        if (q is "video" or "film" or "likeness" || q.Contains("video studio") || q.Contains("avatar"))
        {
            OpenDocument("avatar");
            return;
        }

        if (q.StartsWith("speak "))
        {
            await Twin.SpeakAsync(CommandQuery[6..]).ConfigureAwait(true);
            return;
        }

        if (q.StartsWith("do "))
        {
            if (!_host.CanEdit)
            {
                StatusLine = "Heir mode. Assist stays with the owner.";
                return;
            }

            await Assistant.TalkAsync(CommandQuery[3..]).ConfigureAwait(true);
            return;
        }

        if (q.StartsWith("capture "))
        {
            if (!_host.CanEdit)
            {
                StatusLine = "Heir mode. Filing is locked.";
                return;
            }

            _host.Vault.AddCapture("note", CommandQuery[8..]);
            Archive.Reload();
            return;
        }

        var hit = Dock.FirstOrDefault(d =>
            !d.IsHeader && (d.Id.Contains(q) || d.Label.Contains(q, StringComparison.OrdinalIgnoreCase)));
        if (hit is not null)
        {
            OpenDocument(hit.Id);
        }
    }

    [RelayCommand]
    public void ReopenFirstRun()
    {
        Settings.ReopenSetup();
        FirstRun.ResetToChoose();
        ShowFirstRun = true;
    }

    public void DismissSplash()
    {
        ShowSplash = false;
        ShowFirstRun = !_host.Settings.Current.SetupComplete && !_host.Settings.Current.SetupSkipped;
        OpenDocument("twin");
        _ = OfferHardwareGuideAsync();
        _ = SetupReminder.RefreshAsync();
    }

    private async Task OfferHardwareGuideAsync()
    {
        try
        {
            await ChatFirst.HardwareReady.ConfigureAwait(true);
        }
        catch
        {
            // Offer whatever guide is ready.
        }

        Twin.OfferModelGuide(ChatFirst.ModelGuide);
    }

    private void OpenDocumentFromChatFirst(string id) => OpenDocument(id);

    private void ApplyChatFirstRoute(ChatFirstRoute route)
    {
        ChatFirst.ApplyRoute(route);
        if (route.Kind is ChatFirstCore.KindSettings)
        {
            ChatFirst.OpenSettings();
        }
        else if (route.Kind is ChatFirstCore.KindModels)
        {
            ChatFirst.OpenModels();
        }
        else if (route.Kind is ChatFirstCore.KindBackup)
        {
            ChatFirst.OpenBackup();
        }
    }

    private void CueTwin(ChatFirstRoute route)
    {
        Twin.ReceiveCapabilityCue(ChatFirst.CardLead);
        StatusLine = ChatFirst.HeaderLine;
    }

    private async Task<string?> CaptureShareScreenNoteAsync()
    {
        if (!ChatFirst.MayCaptureScreen)
        {
            return null;
        }

        var jpeg = _host.Screen.CaptureJpeg();
        if (jpeg.Length == 0)
        {
            return null;
        }

        await _host.Ollama.ProbeAsync().ConfigureAwait(true);
        var model = ShareScreenCore.PickVisionModel(_host.Ollama.Models) ?? "qwen2.5vl:7b";
        var seen = await _host.Ollama.CompleteVisionAsync(model, "Describe only what is visible on this screen.", jpeg).ConfigureAwait(true);
        return string.IsNullOrWhiteSpace(seen) ? null : seen;
    }

    private async Task AskByoAsync(string prompt)
    {
        if (!ChatFirst.MayAskByoAi)
        {
            Twin.ReceiveCapabilityCue("Nothing leaves this local Twin until you confirm.");
            return;
        }

        var key = ChatFirst.ReadByoKey();
        if (string.IsNullOrWhiteSpace(key))
        {
            Twin.ReceiveCapabilityCue("Add a provider key in Settings before I can ask another AI.");
            ChatFirst.ConsumeByoConfirm();
            return;
        }

        try
        {
            var request = ByoAiCore.FormatRequest(
                string.IsNullOrWhiteSpace(ChatFirst.ByoAiProvider) ? "openai" : ChatFirst.ByoAiProvider,
                string.IsNullOrWhiteSpace(prompt) ? "Please help with the last sitting." : prompt,
                key,
                ByoAiCore.ResolveModel(
                    string.IsNullOrWhiteSpace(ChatFirst.ByoAiProvider) ? "openai" : ChatFirst.ByoAiProvider,
                    ChatFirst.ByoAiModel),
                ByoAiCore.ResolveBaseUrl(
                    string.IsNullOrWhiteSpace(ChatFirst.ByoAiProvider) ? "openai" : ChatFirst.ByoAiProvider,
                    ChatFirst.ByoAiBaseUrl));
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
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
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(true);
            if (!response.IsSuccessStatusCode)
            {
                Twin.ReceiveCapabilityCue("The other AI did not answer. " + ByoAiCore.Redact(body, key));
                return;
            }

            Twin.ReceiveCapabilityCue(ExtractByoReply(ChatFirst.ByoAiProvider, body) ?? "The other AI returned an empty reply.");
        }
        catch (Exception ex)
        {
            Twin.ReceiveCapabilityCue("The other AI did not answer. " + ByoAiCore.Redact(ex.Message, key));
        }
        finally
        {
            ChatFirst.ConsumeByoConfirm();
        }
    }

    private static string? ExtractByoReply(string? provider, string body)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            var chosen = string.IsNullOrWhiteSpace(provider) ? "openai" : ByoAiCore.NormalizeProvider(provider);
            if (chosen == "anthropic" && root.TryGetProperty("content", out var content) && content.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in content.EnumerateArray())
                {
                    if (item.TryGetProperty("text", out var text))
                    {
                        return text.GetString();
                    }
                }
            }

            if (chosen == "gemini" && root.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0)
            {
                var parts = candidates[0].GetProperty("content").GetProperty("parts");
                if (parts.GetArrayLength() > 0 && parts[0].TryGetProperty("text", out var geminiText))
                {
                    return geminiText.GetString();
                }
            }

            if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
            {
                return choices[0].GetProperty("message").GetProperty("content").GetString();
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    [RelayCommand]
    public void ReopenSetupReminder() => _ = SetupReminder.ReopenAsync();

    [RelayCommand]
    public void StartCoach()
    {
        Coach.Start(_host.Settings.Current.VendorEmail);
        ShowCoach = Coach.IsOpen;
    }

    private void OpenVideoStudio(VideoJobIntent intent)
    {
        var script = intent.UseLastReply ? Twin.LastOfferScript : intent.Script;
        Avatar.ApplyTwinOffer(script, intent.PresetId);
        OpenDocument("avatar");
        StatusLine = intent.DoneLine;
    }

    private void RefreshWindowLine()
    {
        WindowLine = _open.Count == 0 ? "No documents" : string.Join("  ·  ", _open);
    }
}
