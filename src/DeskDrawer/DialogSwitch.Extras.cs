using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace DeskDrawer;

/// The parts of another app's Save / Open dialog beyond name, type and button: what it adds itself (Notepad's "Encoding"), how many files it takes,
/// and what it asks when you press Save ("replace this file?").
public static partial class DialogSwitch
{
    /// A file dialog has a sizing border (old fixed-size ones at least a font of their own). Message boxes and task dialogs ("delete this file?") have
    /// neither, so they are never made see-through (they would stay invisible until Poll gave them back).
    internal static bool CouldBeFileDialog(int style) => (style & 0x40000 /*WS_THICKFRAME*/) != 0 || (style & 0x40 /*DS_SETFONT*/) != 0 && (style & 0x101 /*a message box*/) == 0;

    private const int Visible = 0x10000000;
    private static bool Styled(IntPtr h) => (GetWindowLong(h, -16) & Visible) != 0;   // not IsWindowVisible: the dialog itself is hidden
    private static List<IntPtr> ChildrenOf(IntPtr h, Func<IntPtr, bool> which) { var l = new List<IntPtr>(); EnumChildWindows(h, (c, _) => { if (which(c)) l.Add(c); return true; }, IntPtr.Zero); return l; }

    /// The "save as type" list. Open dialogs and old-style ones: control id 0x470. Windows' current Save dialog: an unnumbered list right under the file name.
    internal static IntPtr TypeCombo(IntPtr dlg)
    {
        IntPtr byId = IntPtr.Zero, name = IntPtr.Zero; var others = new List<IntPtr>();
        foreach (var c in ChildrenOf(dlg, c => ClassOf(c) == "ComboBox"))
        {
            if (GetDlgCtrlID(c) == 0x470) byId = c;
            else if (ClassOf(GetParent(c)) == "FloatNotifySink") { if (GetDlgItem(c, 1001) != IntPtr.Zero) name = c; else others.Add(c); }
        }
        if (byId != IntPtr.Zero || name == IntPtr.Zero) return byId;
        GetWindowRect(name, out var n);
        return others.Select(c => { GetWindowRect(c, out var r); return (c, r); }).Where(x => Math.Abs(x.r.Left - n.Left) <= 8 && x.r.Top > n.Top).OrderBy(x => x.r.Top).Select(x => x.c).FirstOrDefault();
    }

    // ---------- the app's own controls ----------
    private static bool InAppArea(IntPtr c) { var p = GetParent(c); string pc = ClassOf(p); return (pc == "FloatNotifySink" || pc == "RadioButtonList") && Styled(c) && Styled(p); }

    /// An app button or menu in the dialog runs the app's own code on the dialog; the picker can't stand in for that, so such a dialog stays Windows' own.
    internal static bool HasAppButton(IntPtr dlg) => ChildrenOf(dlg, c => ClassOf(c) == "Button" && InAppArea(c) && (GetWindowLong(c, -16) & 0xF) is 0 or 1 or 0xC or 0xD && TextOf(c).Length > 0).Count > 0;   // (Windows' own unlabelled one doesn't count)

    /// Quick look (no calls into the app): has it put controls of its own in there?
    internal static bool HasExtras(IntPtr dlg)
    {
        IntPtr type = TypeCombo(dlg);
        return ChildrenOf(dlg, c => InAppArea(c) && c != type && ClassOf(c) switch { "Button" => true, "ComboBox" => GetDlgItem(c, 1001) == IntPtr.Zero, "Edit" => true, _ => false }).Count > 0;
    }

    /// One control the app added. Kind: label, combo, check, radio, edit. Group ties radio buttons together.
    internal sealed record Extra(IntPtr Hwnd, string Kind, string Label, string[] Items, int Index, bool On, bool Enabled, string Text, IntPtr Group);

    /// The app's controls in the order Windows shows them, with their labels. Labels such as "Encoding:" are drawn text, so this asks Windows' accessibility
    /// tree; values come from the controls themselves. Slow (tens to hundreds of ms): never on the UI thread.
    internal static List<Extra> ReadExtras(IntPtr dlg)
    {
        var list = new List<Extra>();
        var ui = ChildrenOf(dlg, c => ClassOf(c) == "DUIViewWndClassName").FirstOrDefault();
        if (ui == IntPtr.Zero) return list;
        var walker = TreeWalker.RawViewWalker;
        IEnumerable<AutomationElement> Kids(AutomationElement e) { for (var c = walker.GetFirstChild(e); c != null; c = walker.GetNextSibling(c)) yield return c; }
        AutomationElement? Find(AutomationElement e, int depth)
        {
            foreach (var c in Kids(e))
            {
                if (c.Current.AutomationId == "AppControlsModuleInner") return c;
                if (depth < 4 && c.Current.ClassName is not ("SHELLDLL_DefView" or "NamespaceTreeControl") && c.Current.ControlType != ControlType.ToolBar && Find(c, depth + 1) is { } f) return f;
            }
            return null;
        }
        void Collect(AutomationElement e)
        {
            foreach (var c in Kids(e))
            {
                var i = c.Current; var t = i.ControlType; var h = new IntPtr(i.NativeWindowHandle);
                if (h != IntPtr.Zero && !Styled(h)) continue;
                if (t == ControlType.ComboBox && h != IntPtr.Zero)
                {
                    var items = new List<string>(); int n = (int)SendMessage(h, 0x0146 /*CB_GETCOUNT*/, IntPtr.Zero, IntPtr.Zero);
                    for (int k = 0; k < n && k < 100; k++) { var sb = new StringBuilder(512); SendMessage(h, 0x0148 /*CB_GETLBTEXT*/, (IntPtr)k, sb); items.Add(sb.ToString()); }
                    list.Add(new(h, "combo", "", items.ToArray(), (int)SendMessage(h, 0x0147 /*CB_GETCURSEL*/, IntPtr.Zero, IntPtr.Zero), false, IsWindowEnabled(h), "", IntPtr.Zero));
                }
                else if ((t == ControlType.CheckBox || t == ControlType.RadioButton) && h != IntPtr.Zero)
                    list.Add(new(h, t == ControlType.CheckBox ? "check" : "radio", i.Name, Array.Empty<string>(), 0, SendMessage(h, 0x00F0 /*BM_GETCHECK*/, IntPtr.Zero, IntPtr.Zero) == (IntPtr)1, IsWindowEnabled(h), "", GetParent(h)));
                else if (t == ControlType.Edit && h != IntPtr.Zero) list.Add(new(h, "edit", "", Array.Empty<string>(), 0, false, IsWindowEnabled(h), TextOf(h), IntPtr.Zero));
                else if (t == ControlType.Text) { if (i.Name.Length > 0) list.Add(new(h, "label", i.Name, Array.Empty<string>(), 0, false, true, "", IntPtr.Zero)); }
                else
                {
                    if (t == ControlType.Group && i.Name.Length > 0) list.Add(new(IntPtr.Zero, "label", i.Name, Array.Empty<string>(), 0, false, true, "", IntPtr.Zero));
                    Collect(c);
                }
            }
        }
        if (Find(AutomationElement.FromHandle(ui), 0) is { } module) Collect(module);
        return list;
    }

    /// Picks item k of a dialog's list as a click would. The app only gets it on "end of selection": a change notice alone is not passed on.
    private static void Choose(IntPtr combo, int k)
    {
        SendMessage(combo, 0x014E /*CB_SETCURSEL*/, (IntPtr)k, IntPtr.Zero);
        foreach (var code in new[] { 1 /*CBN_SELCHANGE*/, 9 /*CBN_SELENDOK*/, 8 /*CBN_CLOSEUP*/ })
            SendMessage(GetParent(combo), 0x0111 /*WM_COMMAND*/, (IntPtr)((code << 16) | (GetDlgCtrlID(combo) & 0xFFFF)), combo);
    }

    /// Puts what was chosen in the picker into the dialog's own controls, the way a click there would, so the app reads it.
    internal static void WriteExtras(IReadOnlyList<Extra> chosen)
    {
        foreach (var x in chosen)
        {
            var h = x.Hwnd; if (!IsWindow(h)) continue;
            if (x.Kind == "combo" && (int)SendMessage(h, 0x0147, IntPtr.Zero, IntPtr.Zero) != x.Index) Choose(h, x.Index);
            else if (x.Kind == "check" && (SendMessage(h, 0x00F0, IntPtr.Zero, IntPtr.Zero) == (IntPtr)1) != x.On) SendMessage(h, 0x00F5 /*BM_CLICK*/, IntPtr.Zero, IntPtr.Zero);
            else if (x.Kind == "radio" && x.On && SendMessage(h, 0x00F0, IntPtr.Zero, IntPtr.Zero) != (IntPtr)1) SendMessage(h, 0x00F5, IntPtr.Zero, IntPtr.Zero);
            else if (x.Kind == "edit") SendMessage(h, 0x000C /*WM_SETTEXT*/, IntPtr.Zero, x.Text);
        }
    }

    // ---------- one file or several ----------
    /// Does the app take several files? Old-style list: its style says. Current one: what Windows tells screen readers about it. null = not known (yet).
    internal static bool? TakesSeveral(IntPtr dlg)
    {
        var view = ChildrenOf(dlg, c => ClassOf(c) == "SHELLDLL_DefView").FirstOrDefault();
        if (view == IntPtr.Zero) return null;
        var list = ChildrenOf(view, c => ClassOf(c) == "SysListView32").FirstOrDefault();
        if (list != IntPtr.Zero) return (GetWindowLong(list, -16) & 4 /*LVS_SINGLESEL*/) == 0;
        var items = AutomationElement.FromHandle(view).FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsSelectionPatternAvailableProperty, true));
        return items == null ? null : ((SelectionPattern)items.GetCurrentPattern(SelectionPattern.Pattern)).Current.CanSelectMultiple;
    }

    // ---------- the question on Save ----------
    internal sealed record Prompt(string Text, IntPtr[] Buttons, string[] Labels);

    // GetWindowText reads another app's caption without sending it a message, so a busy app can't leave a button blank
    private static string CaptionOf(IntPtr h) { var s = new System.Text.StringBuilder(256); GetWindowText(h, s, s.Capacity); return s.ToString(); }

    /// What the app's question says and which buttons it has, so the picker can ask it itself.
    private static Prompt ReadPrompt(IntPtr q)
    {
        var buttons = ChildrenOf(q, c => ClassOf(c) == "Button" && Styled(c) && Styled(GetParent(c)) && (GetWindowLong(c, -16) & 0xF) is 0 or 1);
        var texts = new List<string>();
        foreach (AutomationElement e in AutomationElement.FromHandle(q).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)))
            if (e.Current.Name.Length > 0) texts.Add(e.Current.Name);
        return new Prompt(string.Join("\n", texts), buttons.ToArray(), buttons.Select(CaptionOf).ToArray());
    }

    /// The questions and errors the dialog has put up are see-through while the picker asks them; they come back with it.
    private static void UnfadeOwned(IntPtr dlg) { foreach (var h in Faded.Where(h => h != dlg && GetWindow(h, 4) == dlg).ToList()) Unfade(h); }

    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr h, int id);
}
