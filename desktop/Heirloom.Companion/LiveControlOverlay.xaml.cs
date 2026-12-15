using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Heirloom.BoxCore;

namespace Heirloom.Companion;

public partial class LiveControlOverlay : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    public LiveControlOverlay()
    {
        InitializeComponent();
    }

    public void Cover()
    {
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    public void Render(OverlayScene scene)
    {
        Stage.Children.Clear();
        if (scene.Steps.Count == 0 && scene.Status.Length == 0)
        {
            return;
        }

        var panel = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1A, 0x18)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xA3, 0x73)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10, 14, 12),
            Width = 320,
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(panel, 28);
        Canvas.SetTop(panel, Math.Max(28, Height - 220));
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = "Live Control",
            Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xA3, 0x73)),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        });
        var progress = new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Value = scene.Progress,
            Height = 4,
            Margin = new Thickness(0, 8, 0, 8),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xA3, 0x73)),
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x11, 0x10)),
        };
        stack.Children.Add(progress);
        for (var index = 0; index < scene.Steps.Count && index < 6; index++)
        {
            stack.Children.Add(new TextBlock
            {
                Text = (index == scene.ActiveStep ? "● " : "○ ") + scene.Steps[index],
                Foreground = new SolidColorBrush(index == scene.ActiveStep ? Color.FromRgb(0xF2, 0xEF, 0xE9) : Color.FromRgb(0xA8, 0xA0, 0x96)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
            });
        }

        if (scene.Status.Length > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = scene.Status,
                Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xA3, 0x73)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            });
        }

        panel.Child = stack;
        Stage.Children.Add(panel);

        foreach (var mark in scene.Marks)
        {
            if (mark.Kind == "highlight")
            {
                var box = new Rectangle
                {
                    Width = Math.Max(1, mark.W),
                    Height = Math.Max(1, mark.H),
                    Fill = new SolidColorBrush(Color.FromArgb(0x55, 0xD4, 0xA3, 0x73)),
                    Stroke = new SolidColorBrush(Color.FromRgb(0xD4, 0xA3, 0x73)),
                    StrokeThickness = 2,
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(box, mark.X);
                Canvas.SetTop(box, mark.Y);
                Stage.Children.Add(box);
            }
            else if (mark.Kind == "cursor")
            {
                var cursor = new Ellipse
                {
                    Width = 14,
                    Height = 14,
                    Fill = new SolidColorBrush(Color.FromArgb(0xCC, 0xD4, 0xA3, 0x73)),
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(cursor, mark.X);
                Canvas.SetTop(cursor, mark.Y);
                Stage.Children.Add(cursor);
            }
            else if (mark.Kind == "arrow")
            {
                Stage.Children.Add(new Line
                {
                    X1 = mark.X,
                    Y1 = mark.Y + mark.H,
                    X2 = mark.X + mark.W,
                    Y2 = mark.Y,
                    Stroke = new SolidColorBrush(Color.FromRgb(0xD4, 0xA3, 0x73)),
                    StrokeThickness = 2,
                    IsHitTestVisible = false,
                });
            }
            else if (mark.Kind == "callout" && mark.Text.Length > 0)
            {
                var callout = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x12, 0x11, 0x10)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xA3, 0x73)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 4, 8, 4),
                    Child = new TextBlock
                    {
                        Text = mark.Text,
                        Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xEF, 0xE9)),
                        MaxWidth = 220,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    IsHitTestVisible = false,
                };
                Canvas.SetLeft(callout, mark.X);
                Canvas.SetTop(callout, mark.Y);
                Stage.Children.Add(callout);
            }
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style | WsExTransparent | WsExToolWindow | WsExNoActivate));
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);
}
