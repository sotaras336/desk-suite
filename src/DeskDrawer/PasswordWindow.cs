using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace DeskDrawer;

/// Asks for an archive's password in the app's own style. Stays open on a wrong one; Cancel gives null.
internal sealed class PasswordWindow : Window
{
    private readonly PasswordBox _box = new();
    private readonly TextBlock _error;
    private readonly Func<string, bool> _opens;
    private string? _result;

    public static string? Ask(Window owner, string file, Func<string, bool> opens)
    {
        var w = new PasswordWindow(file, opens) { Owner = owner };
        w.ShowDialog();
        return w._result;
    }

    internal PasswordWindow(string file, Func<string, bool> opens)
    {
        _opens = opens;
        Title = "Password"; Width = 420; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; SetResourceReference(BackgroundProperty, "MenuBg");
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        SourceInitialized += (_, _) => { int dark = Theme.IsLight ? 0 : 1; Native.DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, 4); };

        var root = new StackPanel { Margin = new Thickness(22, 20, 22, 18) };
        root.Children.Add(Text("PASSWORD NEEDED", 11, "FgDim", FontWeights.SemiBold));
        root.Children.Add(Text(file, 17, "Fg", FontWeights.SemiBold, new Thickness(0, 1, 0, 14)));

        _box.BorderThickness = new Thickness(0); _box.Background = Brushes.Transparent; _box.FontSize = 14; _box.VerticalContentAlignment = VerticalAlignment.Center;
        _box.SetResourceReference(ForegroundProperty, "Fg"); _box.SetResourceReference(PasswordBox.CaretBrushProperty, "Fg");
        System.Windows.Automation.AutomationProperties.SetName(_box, "Password");
        var field = new Border { Height = 34, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(10, 0, 10, 0), Child = _box };
        field.SetResourceReference(Border.BackgroundProperty, "Card"); field.SetResourceReference(Border.BorderBrushProperty, "CardLine");
        root.Children.Add(field);

        _error = Text("Wrong password. Try again.", 12, "Error", FontWeights.Normal, new Thickness(2, 6, 0, 0));
        _error.Visibility = Visibility.Hidden;   // Hidden, not Collapsed: the window must not grow when it appears
        root.Children.Add(_error);
        _box.PasswordChanged += (_, _) => { if (_box.Password.Length > 0) _error.Visibility = Visibility.Hidden; };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(Button("Cancel", false, Close));
        buttons.Children.Add(Button("Extract", true, Go));
        root.Children.Add(buttons);
        Content = root;

        Loaded += (_, _) => _box.Focus();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            else if (e.Key == Key.Enter && _box.IsKeyboardFocused) { e.Handled = true; Go(); }
        };
    }

    private void Go()
    {
        if (_box.Password.Length == 0) return;
        bool ok;
        try { ok = _opens(_box.Password); }
        catch (Exception ex) { _error.Text = ex.Message; _error.TextWrapping = TextWrapping.Wrap; _error.Visibility = Visibility.Visible; return; }
        if (ok) { _result = _box.Password; Close(); return; }
        _box.Clear(); _error.Text = "Wrong password. Try again."; _error.Visibility = Visibility.Visible; _box.Focus();
    }

    /// The same buttons as the "Open with" window.
    private Border Button(string text, bool primary, Action click)
    {
        var t = Text(text, 13.5, primary ? "OnAccent" : "Fg", primary ? FontWeights.SemiBold : FontWeights.Normal); t.HorizontalAlignment = HorizontalAlignment.Center;
        var b = new Border { MinWidth = 88, Padding = new Thickness(16, 8, 16, 8), CornerRadius = new CornerRadius(10), Margin = new Thickness(8, 0, 0, 0), Child = t, Cursor = Cursors.Hand, Background = new SolidColorBrush(Color.FromArgb(0x1C, 255, 255, 255)) };
        if (primary) b.SetResourceReference(Border.BackgroundProperty, "Accent");
        b.MouseLeftButtonUp += (_, _) => click();
        return b;
    }

    private TextBlock Text(string text, double size, string brush, FontWeight weight, Thickness margin = default)
    {
        var t = new TextBlock { Text = text, FontSize = size, FontWeight = weight, Margin = margin, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }
}
