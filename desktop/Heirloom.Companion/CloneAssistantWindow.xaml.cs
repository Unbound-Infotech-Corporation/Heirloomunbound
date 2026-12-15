using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Media.Imaging;
using Heirloom.BoxCore;

namespace Heirloom.Companion;

public partial class CloneAssistantWindow : Window
{
    private readonly CompanionStore _store;
    private readonly LiveControlHost _live;
    private readonly CloneMicCapture _mic = new();
    private readonly CaptionPlayer _player = new();
    private readonly List<CloneRosterItem> _clones = [];
    private string _cloneId = "";
    private bool _allowClose;
    private bool _latched;
    private bool _pointerDown;
    private bool _suppressClick;
    private DateTime _downAt;
    private bool _busy;
    private bool _fromMic;
    private bool _retentionReady;
    private string _learningTab = "";

    public CloneAssistantWindow(CompanionStore store)
    {
        _store = store;
        _live = new LiveControlHost(store, Dispatcher);
        InitializeComponent();
        _live.Changed += PaintLive;
        Speak.IsChecked = store.CloneSpeak;
        PaintIcon(CloneIcons.DefaultId);
    }

    public void LiveHotkey() => _live.Hotkey();

    public void Reveal()
    {
        if (!IsVisible)
        {
            Show();
        }

        Activate();
        _ = ReloadAsync();
    }

    public void Shutdown()
    {
        _mic.Dispose();
        _live.Dispose();
        _player.Dispose();
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            _mic.Stop();
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    private async Task ReloadAsync()
    {
        var json = await GetAsync("/api/clones");
        _clones.Clear();
        _clones.AddRange(CloneRoster.Parse(json).Where(item => item.Enabled || item.IsDefault));
        if (_clones.Count == 0)
        {
            _cloneId = "";
            CloneName.Text = "Twin";
            PaintIcon(CloneIcons.DefaultId);
            Note("Sign in from Settings, then open this again.");
            return;
        }

        var current = _clones.FirstOrDefault(item => item.Id == _cloneId) ?? _clones.FirstOrDefault(item => item.IsDefault) ?? _clones[0];
        await SelectAsync(current);
    }

    private async Task SelectAsync(CloneRosterItem item)
    {
        _cloneId = item.Id;
        CloneName.Text = item.Name;
        PaintIcon(item.Icon);
        PaintSwitcher();
        DeleteClone.Visibility = CloneChrome.ShowDelete(item.IsDefault) ? Visibility.Visible : Visibility.Collapsed;
        ConfirmBar.Visibility = Visibility.Collapsed;
        Transcript.Children.Clear();
        var json = await GetAsync("/api/clone-assistant/" + Uri.EscapeDataString(item.Id) + "/history");
        PaintHistory(json);
    }

    private void PaintSwitcher()
    {
        Switcher.Children.Clear();
        foreach (var item in _clones)
        {
            var button = new Button
            {
                Width = 36,
                Height = 36,
                Margin = new Thickness(0, 0, 8, 0),
                Tag = item.Id,
                ToolTip = item.Name,
                Padding = new Thickness(0),
                Content = new Ellipse
                {
                    Width = 28,
                    Height = 28,
                    Stroke = item.Id == _cloneId ? Gold() : new SolidColorBrush(Color.FromRgb(0x36, 0x32, 0x2E)),
                    StrokeThickness = item.Id == _cloneId ? 2 : 1,
                    Fill = IconBrush(item.Icon),
                },
            };
            button.Click += async (_, _) =>
            {
                var next = _clones.FirstOrDefault(row => row.Id == (string)button.Tag);
                if (next is not null)
                {
                    await SelectAsync(next);
                }
            };
            button.ContextMenu = MenuFor(item);
            Switcher.Children.Add(button);
        }

        var add = new Button
        {
            Content = "+",
            Width = 36,
            Height = 36,
            FontSize = 18,
            Foreground = Gold(),
            ToolTip = "New clone",
        };
        add.Click += async (_, _) => await NewCloneAsync();
        Switcher.Children.Add(add);
    }

    private ContextMenu MenuFor(CloneRosterItem item)
    {
        var menu = new ContextMenu();
        var edit = new MenuItem { Header = "Edit" };
        edit.Click += async (_, _) =>
        {
            if (_cloneId != item.Id)
            {
                await SelectAsync(item);
            }

            OnEdit(this, new RoutedEventArgs());
        };
        var copy = new MenuItem { Header = "Duplicate" };
        copy.Click += async (_, _) =>
        {
            if (_cloneId != item.Id)
            {
                await SelectAsync(item);
            }

            OnDuplicate(this, new RoutedEventArgs());
        };
        menu.Items.Add(edit);
        menu.Items.Add(copy);
        if (CloneChrome.ShowDelete(item.IsDefault))
        {
            var remove = new MenuItem { Header = "Delete" };
            remove.Click += async (_, _) =>
            {
                if (_cloneId != item.Id)
                {
                    await SelectAsync(item);
                }

                OnDelete(this, new RoutedEventArgs());
            };
            menu.Items.Add(remove);
        }

        return menu;
    }

    private async void OnSend(object sender, RoutedEventArgs e) => await SubmitAsync();

    private async void OnDraftKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            return;
        }

        e.Handled = true;
        await SubmitAsync();
    }

    private async Task SubmitAsync()
    {
        var text = (Draft.Text ?? "").Trim();
        if (text.Length == 0 || _busy)
        {
            return;
        }

        if (_live.IsOn)
        {
            Draft.Text = "";
            _live.Submit(text);
            AddBubble("You", text, false);
            return;
        }

        if (_cloneId.Length == 0)
        {
            return;
        }

        var channel = _fromMic ? "mic" : "text";
        _fromMic = false;
        Draft.Text = "";
        _busy = true;
        AddBubble("You", text, false);
        ActivityLine.Text = "";
        try
        {
            var body = JsonSerializer.Serialize(new { text, channel });
            var result = await SendAsync(
                HttpMethod.Post,
                "/api/clone-assistant/" + Uri.EscapeDataString(_cloneId) + "/turn",
                body,
                TimeSpan.FromSeconds(90));
            if (result.Status is < 200 or >= 300)
            {
                Note(result.Status == 0 ? "The box isn't reachable." : "The clone couldn't answer.");
                return;
            }

            PaintTurn(result.Text);
            var turn = CloneTurn.Parse(result.Text);
            await MaybeSpeakAsync(turn.Reply);
            await RunHostPlans(turn.HostActions, approved: true);
        }
        finally
        {
            _busy = false;
        }
    }

    private void PaintTurn(string? json)
    {
        var turn = CloneTurn.Parse(json);
        foreach (var line in turn.Activity)
        {
            ActivityLine.Text = line;
            AddBubble("", line, activity: true);
        }

        if (turn.Reply.Length > 0)
        {
            AddBubble(CloneName.Text, turn.Reply, false);
        }

        foreach (var card in turn.Approvals)
        {
            AddApproval(card);
        }
    }

    private void PaintHistory(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("messages", out var list) || list.GetArrayLength() == 0)
        {
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }

        EmptyHint.Visibility = Visibility.Collapsed;
        foreach (var row in list.EnumerateArray())
        {
            var role = row.TryGetProperty("role", out var kind) ? kind.GetString() ?? "" : "";
            var text = row.TryGetProperty("text", out var body) ? body.GetString() ?? "" : "";
            if (role == "approval")
            {
                var id = row.TryGetProperty("approval_id", out var raw) ? raw.GetString() ?? "" : "";
                var status = row.TryGetProperty("status", out var state) ? state.GetString() ?? "pending" : "pending";
                AddApproval(new CloneApproval(id, text, "", false, status));
            }
            else if (role == "activity")
            {
                AddBubble("", text, activity: true);
            }
            else if (role == "transcript")
            {
                AddBubble("Heard", text, false);
            }
            else if (text.Length > 0)
            {
                AddBubble(role == "user" ? "You" : CloneName.Text, text, false);
            }
        }

        TranscriptScroll.ScrollToEnd();
    }

    private void AddBubble(string who, string text, bool activity)
    {
        EmptyHint.Visibility = Visibility.Collapsed;
        var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (who.Length > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = who,
                FontWeight = FontWeights.SemiBold,
                Foreground = who == "You" ? Gold() : new SolidColorBrush(Color.FromRgb(0xF2, 0xEF, 0xE9)),
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Foreground = activity ? Gold() : new SolidColorBrush(Color.FromRgb(0xF2, 0xEF, 0xE9)),
            FontStyle = activity ? FontStyles.Italic : FontStyles.Normal,
        });
        Transcript.Children.Add(panel);
        TranscriptScroll.ScrollToEnd();
    }

    private void AddApproval(CloneApproval card)
    {
        EmptyHint.Visibility = Visibility.Collapsed;
        var panel = new StackPanel
        {
            Margin = new Thickness(0, 8, 0, 0),
        };
        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1A, 0x18)),
            BorderBrush = Gold(),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12),
            Child = panel,
        };
        panel.Children.Add(new TextBlock { Text = card.Label, Foreground = Gold(), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (card.Reason.Length > 0)
        {
            panel.Children.Add(new TextBlock { Text = card.Reason, Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xEF, 0xE9)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
        }

        if (card.Status == "pending" && card.Id.Length > 0)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var yes = new Button { Content = card.Explicit ? "Delete" : "Approve", Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 0, 8, 0) };
            var no = new Button { Content = "Not now", Padding = new Thickness(12, 4, 12, 4) };
            yes.Click += async (_, _) => await DecideAsync(card.Id, "approve", yes, no);
            no.Click += async (_, _) => await DecideAsync(card.Id, "deny", yes, no);
            row.Children.Add(yes);
            row.Children.Add(no);
            panel.Children.Add(row);
        }
        else if (card.Status.Length > 0)
        {
            panel.Children.Add(new TextBlock { Text = card.Status, Foreground = new SolidColorBrush(Color.FromRgb(0xA8, 0xA0, 0x96)), Margin = new Thickness(0, 4, 0, 0) });
        }

        Transcript.Children.Add(border);
        TranscriptScroll.ScrollToEnd();
    }

    private async Task DecideAsync(string id, string decision, Button yes, Button no)
    {
        yes.IsEnabled = false;
        no.IsEnabled = false;
        var json = await PostAsync(
            "/api/clone-assistant/" + Uri.EscapeDataString(_cloneId) + "/approvals/" + Uri.EscapeDataString(id),
            JsonSerializer.Serialize(new { decision }));
        var parsed = CloneTurn.ReadDecision(json);
        if (decision == "approve" && parsed.Plan is not null)
        {
            string error;
            try
            {
                error = CloneHost.Run(parsed.Plan, new WindowsHost(), approved: true);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                error = "That didn't run on this PC.";
            }

            AddBubble("", error.Length == 0 ? parsed.Plan.Summary : error, activity: true);
        }
        else if (!string.IsNullOrWhiteSpace(parsed.Error))
        {
            AddBubble("", parsed.Error, activity: true);
        }
    }

    private async Task RunHostPlans(IReadOnlyList<HostPlan> plans, bool approved)
    {
        foreach (var plan in plans)
        {
            if (plan.Explicit)
            {
                continue;
            }

            var error = CloneHost.Run(plan, new WindowsHost(), approved);
            if (error.Length > 0)
            {
                AddBubble("", error, activity: true);
            }
        }
    }

    private async Task MaybeSpeakAsync(string reply)
    {
        if (Speak.IsChecked != true || reply.Length == 0 || _cloneId.Length == 0)
        {
            return;
        }

        var spoken = reply.Length > 500 ? reply[..500] : reply;
        var result = await PostRawAsync(
            "/api/clone-assistant/" + Uri.EscapeDataString(_cloneId) + "/speak",
            JsonSerializer.Serialize(new { text = spoken }));
        if (result.Bytes is { Length: > 12 } && result.Bytes[0] == (byte)'R')
        {
            _player.Play(result.Bytes);
        }
    }

    private async void OnEdit(object sender, RoutedEventArgs e)
    {
        var current = Current();
        if (current is null)
        {
            return;
        }

        var json = await GetAsync("/api/clones");
        var raw = FindClone(json, current.Id);
        var editor = new CloneEditorWindow(raw) { Owner = this };
        if (editor.ShowDialog() != true)
        {
            return;
        }

        await SendAsync(HttpMethod.Patch, "/api/clones/" + Uri.EscapeDataString(current.Id), editor.DraftJson);
        await ReloadAsync();
    }

    private async Task NewCloneAsync()
    {
        var editor = new CloneEditorWindow { Owner = this };
        if (editor.ShowDialog() != true)
        {
            return;
        }

        await PostAsync("/api/clones", editor.DraftJson);
        await ReloadAsync();
    }

    private async void OnDuplicate(object sender, RoutedEventArgs e)
    {
        if (_cloneId.Length == 0)
        {
            return;
        }

        await PostAsync("/api/clone-assistant/" + Uri.EscapeDataString(_cloneId) + "/duplicate", "{}");
        await ReloadAsync();
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        var current = Current();
        if (current is null || current.IsDefault)
        {
            return;
        }

        ConfirmText.Text = "Delete " + current.Name + "? The chat on this box goes with it.";
        ConfirmBar.Visibility = Visibility.Visible;
    }

    private void OnCancelDelete(object sender, RoutedEventArgs e) => ConfirmBar.Visibility = Visibility.Collapsed;

    private async void OnConfirmDelete(object sender, RoutedEventArgs e)
    {
        ConfirmBar.Visibility = Visibility.Collapsed;
        var current = Current();
        if (current is null || current.IsDefault)
        {
            return;
        }

        await SendAsync(HttpMethod.Delete, "/api/clones/" + Uri.EscapeDataString(current.Id), null);
        _cloneId = "";
        await ReloadAsync();
    }

    private void OnSpeak(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _store.CloneSpeak = Speak.IsChecked == true;
    }

    private void OnMicDown(object sender, MouseButtonEventArgs e)
    {
        _pointerDown = true;
        _downAt = DateTime.UtcNow;
        if (!_latched)
        {
            StartMic();
        }
    }

    private async void OnMicUp(object sender, MouseButtonEventArgs e)
    {
        var held = (DateTime.UtcNow - _downAt).TotalMilliseconds > 400;
        _pointerDown = false;
        if (!held || _latched)
        {
            return;
        }

        _suppressClick = true;
        await FinishMicAsync(send: true);
    }

    private async void OnMicClick(object sender, RoutedEventArgs e)
    {
        if (_suppressClick)
        {
            _suppressClick = false;
            return;
        }

        _latched = !_latched;
        PaintMic();
        if (_latched)
        {
            StartMic();
            return;
        }

        await FinishMicAsync(send: false);
    }

    private void OnShowLive(object sender, RoutedEventArgs e)
    {
        LivePanel.Visibility = LivePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (LivePanel.Visibility == Visibility.Visible && !_live.IsOn)
        {
            _live.Toggle();
        }
        else if (LivePanel.Visibility != Visibility.Visible && _live.IsOn)
        {
            _live.Toggle();
        }

        PaintLive();
    }

    private void OnLiveDefault(object sender, RoutedEventArgs e) => _live.SetSpeed(LiveSpeed.Default);

    private void OnLiveFast(object sender, RoutedEventArgs e) => _live.SetSpeed(LiveSpeed.Fastest);

    private void OnLiveSlow(object sender, RoutedEventArgs e) => _live.SetSpeed(LiveSpeed.Slow);

    private void OnLivePause(object sender, RoutedEventArgs e) => _live.Pause();

    private void OnLiveResume(object sender, RoutedEventArgs e) => _live.Resume();

    private void OnLiveApprove(object sender, RoutedEventArgs e) => _live.Approve();

    private void OnTeach(object sender, RoutedEventArgs e) => _live.SetTeach(TeachMe.IsChecked == true);

    private void OnDraftChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_live.IsOn)
        {
            _live.Partial(Draft.Text ?? "");
        }
    }

    private void PaintLive()
    {
        var session = _live.Session;
        var backend = _live.IsOn ? _live.Backend : "off";
        LiveStatus.Text = _live.IsOn
            ? session.Phase + " · " + session.Speed + " · " + backend + (session.Note.Length > 0 ? " · " + session.Note : "")
            : "Off. Turn it on to drive this PC. Frames and audio stay in memory.";
        LiveSteps.Text = session.Steps.Count == 0
            ? ""
            : string.Join("\n", session.Steps.Select((step, index) => (index == session.Scene.ActiveStep ? "● " : "○ ") + step.Summary));
        ShowLive.Content = _live.IsOn ? "Live on" : "Live";
    }

    private void StartMic()
    {
        if (_live.IsOn)
        {
            if (!_mic.StartStream(_live.OnPcm))
            {
                Note("The microphone isn't available.");
                _latched = false;
            }
            else
            {
                Note("Listening...");
            }

            PaintMic();
            return;
        }

        if (!_mic.Start())
        {
            Note("The microphone isn't available.");
            _latched = false;
            PaintMic();
        }
        else
        {
            Note("Listening...");
            PaintMic();
        }
    }

    private async Task FinishMicAsync(bool send)
    {
        if (_live.IsOn)
        {
            _mic.StopStream();
            PaintMic();
            _live.EndUtterance();
            return;
        }

        var wav = _mic.Stop();
        PaintMic();
        if (wav.Length == 0 || _cloneId.Length == 0)
        {
            Note(_latched ? "Listening..." : "");
            return;
        }

        Note("Hearing...");
        var heard = await BoxClient.ExchangeBytesAsync(
            _store.BoxUrl, _store.Pin, _store.CaPem, _store.Session() ?? "",
            "/api/clone-assistant/" + Uri.EscapeDataString(_cloneId) + "/hear",
            wav, "audio/wav");
        var text = "";
        if (heard.Status == 200 && heard.Text is not null)
        {
            using var doc = JsonDocument.Parse(heard.Text);
            text = doc.RootElement.TryGetProperty("text", out var value) ? value.GetString() ?? "" : "";
        }
        else
        {
            Note("Hearing is not installed on this box.");
            return;
        }

        if (text.Length == 0)
        {
            Note("");
            return;
        }

        _fromMic = true;

        if (send && CloneMic.SendOnRelease(releasedFromHold: true, toggleLatched: false))
        {
            Draft.Text = text;
            await SubmitAsync();
        }
        else
        {
            Draft.Text = text;
            Note("");
        }
    }

    private void PaintMic()
    {
        var on = CloneMic.Capture(_latched, _pointerDown);
        Mic.Content = on ? "Mic on" : "Mic";
        Mic.Foreground = on ? new SolidColorBrush(Color.FromRgb(0x12, 0x11, 0x10)) : Gold();
        Mic.Background = on ? Gold() : new SolidColorBrush(Color.FromRgb(0x1C, 0x1A, 0x18));
    }

    private void PaintIcon(string icon)
    {
        Portrait.Fill = IconBrush(icon);
    }

    private static Brush IconBrush(string icon)
    {
        var id = CloneIcons.Normalize(icon);
        try
        {
            var image = new BitmapImage(new Uri($"pack://application:,,,/Heirloom.Companion;component/Assets/clone-icons/{id}.png", UriKind.Absolute));
            return new ImageBrush(image) { Stretch = Stretch.UniformToFill };
        }
        catch (IOException)
        {
            return Gold();
        }
        catch (NotSupportedException)
        {
            return Gold();
        }
    }

    private CloneRosterItem? Current() => _clones.FirstOrDefault(item => item.Id == _cloneId);

    private void Note(string text) => ActivityLine.Text = text;

    private static SolidColorBrush Gold() => new(Color.FromRgb(0xD4, 0xA3, 0x73));

    private async Task<string?> GetAsync(string path)
    {
        var result = await SendAsync(HttpMethod.Get, path, null);
        return result.Status is >= 200 and < 300 ? result.Text : null;
    }

    private async Task<string?> PostAsync(string path, string json, TimeSpan? timeout = null)
    {
        var result = await SendAsync(HttpMethod.Post, path, json, timeout);
        return result.Text;
    }

    private Task<BoxExchange> PostRawAsync(string path, string json) =>
        SendAsync(HttpMethod.Post, path, json, TimeSpan.FromSeconds(30));

    private async Task<BoxExchange> SendAsync(HttpMethod method, string path, string? json, TimeSpan? timeout = null)
    {
        var token = _store.Session() ?? "";
        if (token.Length == 0)
        {
            Note("Sign in from Settings to talk to a clone.");
            return new BoxExchange(0, null, null);
        }

        try
        {
            return await BoxClient.ExchangeAsync(
                _store.BoxUrl, _store.Pin, _store.CaPem, token, path, json, method, timeout ?? TimeSpan.FromSeconds(30));
        }
        catch (Exception)
        {
            Note("The box isn't reachable.");
            return new BoxExchange(0, null, null);
        }
    }

    private static string FindClone(string? json, string id)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "{}";
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("clones", out var list))
        {
            return "{}";
        }

        foreach (var row in list.EnumerateArray())
        {
            var cid = row.TryGetProperty("clone_id", out var raw) ? raw.GetString() : "";
            if (cid == id)
            {
                return row.GetRawText();
            }
        }

        return "{}";
    }

    private void OnShowHistory(object sender, RoutedEventArgs e) => ShowLearning("history");

    private void OnShowLearned(object sender, RoutedEventArgs e) => ShowLearning("learned");

    private void OnShowSources(object sender, RoutedEventArgs e) => ShowLearning("sources");

    private async void ShowLearning(string tab)
    {
        if (_learningTab == tab && LearningPanel.Visibility == Visibility.Visible)
        {
            LearningPanel.Visibility = Visibility.Collapsed;
            _learningTab = "";
            return;
        }

        _learningTab = tab;
        LearningPanel.Visibility = Visibility.Visible;
        HistoryPane.Visibility = tab == "history" ? Visibility.Visible : Visibility.Collapsed;
        LearnedPane.Visibility = tab == "learned" ? Visibility.Visible : Visibility.Collapsed;
        SourcesPane.Visibility = tab == "sources" ? Visibility.Visible : Visibility.Collapsed;
        if (tab == "history")
        {
            EnsureRetention();
            await SearchHistoryAsync();
        }
        else if (tab == "learned")
        {
            await LoadDigestAsync();
        }
        else
        {
            await LoadSourcesAsync();
        }
    }

    private void EnsureRetention()
    {
        if (Retention.Items.Count > 0)
        {
            return;
        }

        Retention.Items.Add(new ComboBoxItem { Content = "Keep forever", Tag = "forever" });
        Retention.Items.Add(new ComboBoxItem { Content = "1 year", Tag = "365d" });
        Retention.Items.Add(new ComboBoxItem { Content = "90 days", Tag = "90d" });
        Retention.Items.Add(new ComboBoxItem { Content = "30 days", Tag = "30d" });
        Retention.Items.Add(new ComboBoxItem { Content = "7 days", Tag = "7d" });
        Autonomy.Items.Add(new ComboBoxItem { Content = "Ask me first", Tag = "ask" });
        Autonomy.Items.Add(new ComboBoxItem { Content = "On its own", Tag = "autonomous" });
    }

    private async void OnSearchHistory(object sender, RoutedEventArgs e) => await SearchHistoryAsync();

    private async Task SearchHistoryAsync()
    {
        if (_cloneId.Length == 0)
        {
            return;
        }

        var query = Uri.EscapeDataString(HistoryQuery.Text ?? "");
        var json = await GetAsync(
            "/api/clone-assistant/learning/history?clone_id=" + Uri.EscapeDataString(_cloneId) + "&q=" + query);
        HistoryHits.Text = FormatHistory(json);
    }

    private async void OnCopyHistory(object sender, RoutedEventArgs e)
    {
        if (_cloneId.Length == 0)
        {
            return;
        }

        var result = await SendAsync(
            HttpMethod.Get,
            "/api/clone-assistant/learning/history/export?clone_id=" + Uri.EscapeDataString(_cloneId) + "&format=text",
            null);
        if (result.Status is < 200 or >= 300 || string.IsNullOrEmpty(result.Text))
        {
            Note("Couldn't copy the history.");
            return;
        }

        try
        {
            Clipboard.SetText(result.Text);
            Note("Copied the history.");
        }
        catch (Exception)
        {
            Note("Couldn't copy the history.");
        }
    }

    private async void OnRetention(object sender, SelectionChangedEventArgs e)
    {
        if (!_retentionReady || Retention.SelectedItem is not ComboBoxItem item)
        {
            return;
        }

        var tag = item.Tag as string ?? "forever";
        await PutLearningAsync(JsonSerializer.Serialize(new { retention = tag }));
    }

    private async Task LoadDigestAsync()
    {
        var json = await GetAsync("/api/clone-assistant/learning/digest");
        DigestBody.Text = CloneLearning.FormatDigest(json);
        var metrics = await GetAsync(
            "/api/clone-assistant/learning/metrics?clone_id=" + Uri.EscapeDataString(_cloneId));
        MetricsLine.Text = FormatMetrics(metrics);
    }

    private async void OnRunLearning(object sender, RoutedEventArgs e)
    {
        if (_cloneId.Length == 0 || _busy)
        {
            return;
        }

        _busy = true;
        Note("Looking through what I didn't know...");
        try
        {
            var body = JsonSerializer.Serialize(new { clone_id = _cloneId });
            var result = await SendAsync(HttpMethod.Post, "/api/clone-assistant/learning/run", body, TimeSpan.FromSeconds(120));
            if (result.Status is < 200 or >= 300)
            {
                Note("The nightly pass didn't finish.");
                return;
            }

            DigestBody.Text = CloneLearning.FormatDigest(result.Text);
            Note("");
            await LoadDigestAsync();
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnMarkWrong(object sender, RoutedEventArgs e)
    {
        if (_cloneId.Length == 0)
        {
            return;
        }

        var json = await GetAsync("/api/clone-assistant/" + Uri.EscapeDataString(_cloneId) + "/history");
        var messageId = LastAssistantId(json);
        if (messageId.Length == 0)
        {
            Note("There isn't an answer to mark yet.");
            return;
        }

        var body = JsonSerializer.Serialize(new { clone_id = _cloneId, message_id = messageId, signal = "down", note = "" });
        var result = await PostRawAsync("/api/clone-assistant/learning/feedback", body);
        Note(result.Status is >= 200 and < 300 ? "I'll look at that one again." : "Couldn't save that.");
    }

    private async Task LoadSourcesAsync()
    {
        EnsureRetention();
        var json = await GetAsync("/api/clone-assistant/learning/settings");
        PaintSources(json);
    }

    private async void OnSaveSources(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(QuietHour.Text, out var hour))
        {
            hour = 3;
        }

        if (!int.TryParse(DailyCap.Text, out var daily))
        {
            daily = 100;
        }

        if (!int.TryParse(MonthlyCap.Text, out var monthly))
        {
            monthly = 1000;
        }

        var autonomy = (Autonomy.SelectedItem as ComboBoxItem)?.Tag as string ?? "ask";
        var body = JsonSerializer.Serialize(new
        {
            quiet_hour = Math.Clamp(hour, 0, 23),
            timezone = string.IsNullOrWhiteSpace(TimeZoneBox.Text) ? "UTC" : TimeZoneBox.Text.Trim(),
            autonomy,
            global_daily_cents = Math.Max(0, daily),
            global_monthly_cents = Math.Max(0, monthly),
        });
        var saved = await PutLearningAsync(body);
        Note(saved ? "Saved." : "Couldn't save that.");
    }

    private void PaintSources(string? json)
    {
        _retentionReady = false;
        ProviderList.Children.Clear();
        if (string.IsNullOrWhiteSpace(json))
        {
            QuietHour.Text = "3";
            TimeZoneBox.Text = "UTC";
            DailyCap.Text = "100";
            MonthlyCap.Text = "1000";
            SelectTag(Autonomy, "ask");
            SelectTag(Retention, "forever");
            foreach (var spec in CloneLearning.Catalog)
            {
                ProviderList.Children.Add(ProviderRow(spec.Id, spec.Label, spec.Kind, spec.EnabledByDefault, "", ""));
            }

            _retentionReady = true;
            return;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        QuietHour.Text = root.TryGetProperty("quiet_hour", out var hour) ? hour.ToString() : "3";
        TimeZoneBox.Text = TextOf(root, "timezone", "UTC");
        DailyCap.Text = root.TryGetProperty("global_daily_cents", out var daily) ? daily.ToString() : "100";
        MonthlyCap.Text = root.TryGetProperty("global_monthly_cents", out var monthly) ? monthly.ToString() : "1000";
        SelectTag(Autonomy, TextOf(root, "autonomy", "ask"));
        SelectTag(Retention, TextOf(root, "retention", "forever"));
        if (root.TryGetProperty("providers", out var providers) && providers.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in providers.EnumerateArray())
            {
                var id = TextOf(row, "id", "");
                if (id.Length == 0)
                {
                    continue;
                }

                var enabled = row.TryGetProperty("enabled", out var flag) && flag.ValueKind == JsonValueKind.True;
                ProviderList.Children.Add(ProviderRow(
                    id,
                    TextOf(row, "label", id),
                    TextOf(row, "kind", ""),
                    enabled,
                    TextOf(row, "key_preview", ""),
                    CloneText(row)));
            }
        }

        _retentionReady = true;
    }

    private UIElement ProviderRow(string id, string label, string kind, bool enabled, string preview, string clones)
    {
        var local = id == "ollama" || kind == "local";
        var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var toggle = new CheckBox
        {
            Content = local ? label + " (always on)" : label + (preview.Length > 0 ? " · " + preview : ""),
            IsChecked = local || enabled,
            IsEnabled = !local,
            Foreground = Gold(),
            Margin = new Thickness(0, 0, 0, 4),
        };
        if (local)
        {
            stack.Children.Add(toggle);
            return stack;
        }

        toggle.Checked += async (_, _) =>
        {
            if (!local)
            {
                await SaveProviderFlagAsync(id, true);
            }
        };
        toggle.Unchecked += async (_, _) => await SaveProviderFlagAsync(id, false);
        stack.Children.Add(toggle);
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var key = new PasswordBox
            {
                Width = 160,
                Background = new SolidColorBrush(Color.FromRgb(0x12, 0x11, 0x10)),
                Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xEF, 0xE9)),
            };
            AutomationProperties.SetName(key, "API key for " + label);
            var save = new Button { Content = "Save key", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0) };
            save.Click += async (_, _) =>
            {
                var secret = key.Password;
                key.Password = "";
                if (secret.Length == 0)
                {
                    return;
                }

                var body = JsonSerializer.Serialize(new
                {
                    providers = new[] { new { id, api_key = secret } },
                });
                secret = "";
                var ok = await PutLearningAsync(body);
                Note(ok ? "Key saved on this box." : "Couldn't save that key.");
            };
            row.Children.Add(key);
            row.Children.Add(save);
            var allow = new TextBox
            {
                Width = 120,
                Margin = new Thickness(8, 0, 0, 0),
                Padding = new Thickness(4, 2, 4, 2),
                Text = clones,
                Background = new SolidColorBrush(Color.FromRgb(0x12, 0x11, 0x10)),
                Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xEF, 0xE9)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x36, 0x32, 0x2E)),
                ToolTip = "Clone ids, comma separated. Blank means all of them.",
            };
            AutomationProperties.SetName(allow, "Clones for " + label);
            allow.LostFocus += async (_, _) =>
            {
                var text = (allow.Text ?? "").Trim();
                string[]? list = text.Length == 0
                    ? null
                    : text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var patch = JsonSerializer.Serialize(new { providers = new[] { new { id, clones = list } } });
                await PutLearningAsync(patch);
            };
            row.Children.Add(allow);
            stack.Children.Add(row);
        }

        return stack;
    }

    private async Task SaveProviderFlagAsync(string id, bool enabled)
    {
        var body = JsonSerializer.Serialize(new { providers = new[] { new { id, enabled } } });
        await PutLearningAsync(body);
    }

    private async Task<bool> PutLearningAsync(string json)
    {
        var result = await SendAsync(HttpMethod.Put, "/api/clone-assistant/learning/settings", json);
        return result.Status is >= 200 and < 300;
    }

    private static string FormatHistory(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "Nothing kept yet.";
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("messages", out var list) || list.GetArrayLength() == 0)
        {
            return "Nothing kept yet.";
        }

        var lines = new List<string>();
        foreach (var row in list.EnumerateArray())
        {
            var role = TextOf(row, "role", "");
            var channel = TextOf(row, "channel", "");
            var text = TextOf(row, "text", "");
            var tool = TextOf(row, "tool", "");
            if (text.Length == 0 && tool.Length == 0)
            {
                continue;
            }

            var who = channel.Length == 0 ? role : role + " " + channel;
            lines.Add(who + ": " + (text.Length > 0 ? text : tool));
        }

        return lines.Count == 0 ? "Nothing kept yet." : string.Join("\n", lines);
    }

    private static string FormatMetrics(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "";
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var opened = root.TryGetProperty("opened", out var o) ? o.ToString() : "0";
        var answered = root.TryGetProperty("answered", out var a) ? a.ToString() : "0";
        var needs = root.TryGetProperty("needs_user", out var n) ? n.ToString() : "0";
        var confidence = root.TryGetProperty("confidence_avg", out var c) ? c.ToString() : "0";
        return opened + " opened · " + answered + " answered · " + needs + " to ask you · confidence " + confidence;
    }

    private static string LastAssistantId(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "";
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("messages", out var list))
        {
            return "";
        }

        var id = "";
        foreach (var row in list.EnumerateArray())
        {
            if (TextOf(row, "role", "") == "assistant")
            {
                id = TextOf(row, "message_id", "");
            }
        }

        return id;
    }

    private static void SelectTag(ComboBox box, string tag)
    {
        foreach (var entry in box.Items)
        {
            if (entry is ComboBoxItem item && item.Tag as string == tag)
            {
                box.SelectedItem = item;
                return;
            }
        }

        if (box.Items.Count > 0)
        {
            box.SelectedIndex = 0;
        }
    }

    private static string CloneText(JsonElement row)
    {
        if (!row.TryGetProperty("clones", out var clones) || clones.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        return string.Join(", ", clones.EnumerateArray().Select(item => item.GetString()).Where(item => !string.IsNullOrWhiteSpace(item)));
    }

    private static string TextOf(JsonElement row, string name, string fallback) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback
            : fallback;
}

internal sealed class WindowsHost : IHostShell
{
    public void Start(string file, string arguments)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, arguments) { UseShellExecute = true });
    }

    public void OpenUrl(string url)
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
    }

    public void WriteText(string path, string text) => File.WriteAllText(path, text);

    public void CopyFile(string source, string dest) => File.Copy(source, dest, overwrite: false);

    public void MoveFile(string source, string dest) => File.Move(source, dest);

    public void DeleteFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public void WriteClipboard(string text) => Clipboard.SetText(text);

    public string ReadClipboard() => Clipboard.ContainsText() ? Clipboard.GetText() : "";

    public byte[] CaptureScreen() => [];
}
