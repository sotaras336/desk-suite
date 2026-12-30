using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeskDrawer;

/// Picker mode, the extra rows: the controls the app added to its dialog, and the question it asks on Save.
public partial class MainWindow
{
    private readonly List<(DialogSwitch.Extra Was, Func<DialogSwitch.Extra> Now)> _extras = new();
    private bool _pickMany = true;
    private bool _pickHold; private int _pickFrames;   // the picker stays cloaked while the app's controls are being read, so they never pop in

    internal void PickHold() => _pickHold = true;
    internal void PickRelease() => _pickHold = false;

    /// The app takes one file only: like Windows' own window, picking another replaces the pick.
    internal void PickMany(bool many) { _pickMany = many; UpdateTicks(); if (!many) PickSelection(); }
    internal bool PickIsSave => _pickSave && !_pickFolder;
    // the older dialogs look the same for Save and Open: only the button's word tells, and that depends on the language and the app. Either kind may ask.
    private bool _pickOld;
    internal bool PickMayAsk => (_pickSave || _pickOld) && !_pickFolder;

    private void PickExtraReset()
    {
        _extras.Clear(); PickExtra.Children.Clear(); PickExtra.Visibility = Visibility.Collapsed; PickExtra.MinHeight = 0;
        _pickMany = !(_pickSave || _pickFolder); _pickHold = false; PickAskDone(); UpdateTicks();
    }

    private static string Plain(string label) => label.Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&");


    internal void PickExtras(List<DialogSwitch.Extra> list)
    {
        _extras.Clear(); PickExtra.Children.Clear();
        foreach (var x in list)
        {
            FrameworkElement el;
            if (x.Kind == "label") el = new TextBlock { Text = Plain(x.Label), Foreground = (Brush)FindResource("FgDim"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            else if (x.Kind == "edit")
            {
                var box = new TextBox { Style = (Style)FindResource("Field"), Text = x.Text, Width = 200 };
                el = box; _extras.Add((x, () => x with { Text = box.Text }));
            }
            else if (x.Kind == "combo")
            {
                int index = x.Index;
                var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 240, VerticalAlignment = VerticalAlignment.Center };
                void Show() => text.Text = index >= 0 && index < x.Items.Length ? x.Items[index] : "";
                var row = new StackPanel { Orientation = Orientation.Horizontal }; row.Children.Add(text);
                row.Children.Add(new TextBlock { Text = "\uE70D", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 10, Margin = new Thickness(10, 1, 0, 0), Foreground = (Brush)FindResource("FgDim"), VerticalAlignment = VerticalAlignment.Center });
                var button = new Button { Style = (Style)FindResource("Cmd"), Content = row, Focusable = true };
                button.Click += (_, _) =>
                {
                    var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Top };
                    for (int i = 0; i < x.Items.Length; i++)
                    {
                        int k = i; var item = new MenuItem { Header = (k == index ? "✓  " : "     ") + x.Items[k].Replace("_", "__") };
                        item.Click += (_, _) => { index = k; Show(); }; menu.Items.Add(item);
                    }
                    button.ContextMenu = menu; menu.IsOpen = true;
                };
                Show(); var pill = new Border { Child = button, CornerRadius = new CornerRadius(17), BorderThickness = new Thickness(1) }; pill.SetResourceReference(Border.BorderBrushProperty, "CardLine");
                el = pill; _extras.Add((x, () => x with { Index = index }));
            }
            else
            {
                System.Windows.Controls.Primitives.ToggleButton toggle = x.Kind == "radio" ? new RadioButton { GroupName = "pickx" + x.Group } : new CheckBox();
                var glyph = new TextBlock { FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 15, Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                void Paint() { bool on = toggle.IsChecked == true; glyph.Text = x.Kind == "radio" ? on ? "\uECCB" : "\uECCA" : on ? "\uE73A" : "\uE739"; glyph.SetResourceReference(TextBlock.ForegroundProperty, on ? "Accent" : "FgDim"); }
                var row = new StackPanel { Orientation = Orientation.Horizontal }; row.Children.Add(glyph); row.Children.Add(new TextBlock { Text = Plain(x.Label), VerticalAlignment = VerticalAlignment.Center });
                toggle.Template = (ControlTemplate)PickExtra.FindResource("PickToggle"); toggle.Content = row; toggle.IsChecked = x.On; AutomationProperties.SetName(toggle, Plain(x.Label));
                toggle.Checked += (_, _) => Paint(); toggle.Unchecked += (_, _) => Paint(); Paint();
                el = toggle; _extras.Add((x, () => x with { On = toggle.IsChecked == true }));
            }
            el.IsEnabled = x.Enabled; el.Margin = new Thickness(0, 0, x.Kind == "label" ? 8 : 16, 6);
            PickExtra.Children.Add(el);
        }
        PickExtra.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// What differs from what the dialog held. (Changed only: an app that re-shows its options for another file type keeps its own values for the rest.)
    // shortcut: options that the app swaps when the file type changes are not re-read; re-read them on a type change if an app that does that turns up
    internal List<DialogSwitch.Extra> PickExtraValues() => _extras.Select(e => (e.Was, New: e.Now())).Where(e => e.New != e.Was).Select(e => e.New).ToList();

    // ---------- the question on Save ----------
    private Action<int>? _ask; private int _askEscape; private long _askedAt;
    internal bool PickAsking => _ask != null;
    internal List<Button> PickAskButtonList { get; } = new();

    /// The app's question, in place of the name row, with its own buttons. The last one (No / Cancel) has the keyboard and is what Esc presses, so Enter never
    /// overwrites anything (Windows' older box starts on "Yes").
    internal void PickAsk(string text, string[] labels, Action<int> chosen)
    {
        int def = labels.Length - 1;
        _askedAt = long.MaxValue; Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => _askedAt = Environment.TickCount64);   // counts from when it is drawn: clicks made before that are handled after
        PickAskText.Text = text.Replace("\r", "").Replace("\n", " "); PickAskText.ToolTip = text;
        PickAskButtons.Children.Clear(); PickAskButtonList.Clear(); _ask = chosen; _askEscape = labels.Length - 1;
        PickAskRow.IsEnabled = true;   // a second question: the row was greyed when the first was answered
        for (int i = 0; i < labels.Length; i++)
        {
            int k = i;
            var b = new Button { Content = Plain(labels[i]), Focusable = true, Margin = new Thickness(6, 0, 0, 0), MinWidth = 72, Tag = labels[i] };
            if (i == def) { b.Template = PickOk.Template; b.Height = 34; b.SetResourceReference(ForegroundProperty, "OnAccent"); }
            else b.Style = (Style)FindResource("Cmd");
            b.Focusable = true; b.Click += (_, _) => PickChose(k);
            PickAskButtons.Children.Add(b); PickAskButtonList.Add(b);
        }
        PickNameRow.Visibility = Visibility.Hidden; PickAskRow.Visibility = Visibility.Visible;   // hidden, not collapsed: the bar keeps its height
        PickFront(); PickAskButtonList[def].Focus();
    }

    /// The question takes the place of the name row, so a button of it sits where Save was: the second click of a double-click on Save (or a "y" still being
    /// typed) must not answer it. Only Esc and the window's X (sure) act at once: they say no.
    private void PickChose(int i, bool sure = false)
    {
        var a = _ask; if (a == null || !sure && Environment.TickCount64 - _askedAt < PickGetDoubleClickTime()) return;
        _ask = null; PickAskRow.IsEnabled = false; a(i);
    }
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetDoubleClickTime")] private static extern uint PickGetDoubleClickTime();

    private void PickAskKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { PickChose(_askEscape, sure: true); e.Handled = true; return; }
        if (e.IsRepeat) { e.Handled = true; return; }   // a key that is being held down answers nothing
        for (int i = 0; i < PickAskButtonList.Count; i++)   // Y / N, as in Windows' own question
            if (PickAskButtonList[i].Tag is string l && l.IndexOf('&') is int a and >= 0 && a + 1 < l.Length && e.Key.ToString().Equals(l.Substring(a + 1, 1), StringComparison.OrdinalIgnoreCase)) { PickChose(i); e.Handled = true; return; }
    }

    private void PickAskDone() { _ask = null; PickAskRow.Visibility = Visibility.Collapsed; PickAskRow.IsEnabled = true; PickNameRow.Visibility = Visibility.Visible; }

    /// The dialog moved to another folder while answering (see DialogSwitch.Answered): a full path left in the name box would still point at the old one.
    internal void PickFollow(string folder)
    {
        if (Path.IsPathRooted(PickName.Text)) { PickName.Text = Path.GetFileName(PickName.Text); PickSelectStem(); }
        NavigateTab(_tab, folder, push: false);
    }

    /// Answered "no": the dialog is still waiting, so is the picker, with the name ready to be changed.
    internal void PickAgain() { PickAskDone(); Result = null; _pickAnswered = false; PickFront(); PickName.Focus(); PickSelectStem(); }
}
