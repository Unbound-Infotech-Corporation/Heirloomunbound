using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Heirloom.BoxCore;

namespace Heirloom.Companion;

public partial class CloneEditorWindow : Window
{
    private readonly CheckBox[] _skills;
    private readonly CheckBox[] _phase;

    public string DraftJson { get; private set; } = "";

    public CloneEditorWindow(string? existingJson = null)
    {
        InitializeComponent();
        Voice.ItemsSource = new[] { "owner", "neutral", "off" };
        Tier.ItemsSource = new[] { "auto", "xl", "large", "medium", "small", "compact", "cpu" };
        Voice.SelectedIndex = 1;
        Tier.SelectedIndex = 0;
        IconGilded.Content = (object?)IconImage("gilded-bust") ?? "Gilded";
        IconBronze.Content = (object?)IconImage("bronze-mask") ?? "Bronze";
        IconEcho.Content = (object?)IconImage("twin-echo") ?? "Echo";
        _skills = Checks(Skills, ("calendar", "Calendar"), ("email", "Email"), ("files", "Files"), ("notes", "Notes"), ("reminders", "Reminders"), ("web", "Web"), ("archive", "Vault"));
        _phase = Checks(Phase2, ("pc_actions", "This PC"), ("browser", "Browser"), ("planner", "Planner"), ("routines", "Routines"), ("handoff", "Handoff"), ("image", "Images"), ("documents", "Documents"));
        if (!string.IsNullOrWhiteSpace(existingJson))
        {
            Title = "Edit clone";
            Apply(existingJson);
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0)
        {
            NameBox.Focus();
            return;
        }

        var icon = IconBronze.IsChecked == true ? "bronze-mask" : IconEcho.IsChecked == true ? "twin-echo" : "gilded-bust";
        var body = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["role"] = (Instructions.Text ?? "").Trim(),
            ["instructions"] = (Instructions.Text ?? "").Trim(),
            ["icon"] = icon,
            ["voice"] = Voice.SelectedItem as string ?? "neutral",
            ["model_tier"] = Tier.SelectedItem as string ?? "auto",
            ["skills"] = _skills.Where(box => box.IsChecked == true).Select(box => (string)box.Tag).ToArray(),
            ["phase2"] = _phase.ToDictionary(box => (string)box.Tag, box => box.IsChecked == true),
            ["documents_folder"] = (Folder.Text ?? "").Trim(),
            ["enabled"] = true,
        };
        DraftJson = JsonSerializer.Serialize(body);
        DialogResult = true;
    }

    private void Apply(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        NameBox.Text = Str(root, "name");
        Instructions.Text = Str(root, "instructions");
        if (Instructions.Text.Length == 0)
        {
            Instructions.Text = Str(root, "role");
        }

        Folder.Text = Str(root, "documents_folder");
        Select(Voice, Str(root, "voice"));
        Select(Tier, Str(root, "model_tier"));
        var icon = Str(root, "icon");
        IconBronze.IsChecked = icon == "bronze-mask";
        IconEcho.IsChecked = icon == "twin-echo";
        IconGilded.IsChecked = icon != "bronze-mask" && icon != "twin-echo";
        if (root.TryGetProperty("skills", out var skills) && skills.ValueKind == JsonValueKind.Array)
        {
            var on = skills.EnumerateArray().Select(item => item.GetString()).ToHashSet();
            foreach (var box in _skills)
            {
                box.IsChecked = on.Contains((string)box.Tag);
            }
        }

        if (root.TryGetProperty("phase2", out var phase) && phase.ValueKind == JsonValueKind.Object)
        {
            foreach (var box in _phase)
            {
                var key = (string)box.Tag;
                box.IsChecked = phase.TryGetProperty(key, out var flag) && flag.ValueKind == JsonValueKind.True;
            }
        }
    }

    private static void Select(ComboBox box, string value)
    {
        if (value.Length == 0)
        {
            return;
        }

        box.SelectedItem = value;
    }

    private static string Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static Image? IconImage(string id)
    {
        try
        {
            return new Image
            {
                Width = 48,
                Height = 48,
                Source = new BitmapImage(new Uri($"pack://application:,,,/Heirloom.Companion;component/Assets/clone-icons/{id}.png", UriKind.Absolute)),
            };
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException)
        {
            return null;
        }
    }

    private static CheckBox[] Checks(Panel panel, params (string Id, string Label)[] items)
    {
        var boxes = new CheckBox[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            boxes[i] = new CheckBox
            {
                Content = items[i].Label,
                Tag = items[i].Id,
                Margin = new Thickness(0, 0, 12, 6),
                Foreground = System.Windows.Media.Brushes.White,
            };
            panel.Children.Add(boxes[i]);
        }

        return boxes;
    }
}
