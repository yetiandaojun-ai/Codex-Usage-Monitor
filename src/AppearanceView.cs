using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace UsageDesk;

public partial class Dashboard
{
    TextBlock? scaleNote;
    void ShowEffectiveScale()
    {
        if (scaleNote == null)
            return;
        var actual = (int)Math.Round(displayScale * 100);
        scaleNote.Text = actual < prefs.UiPercent - 1 ?
            T($"当前窗口适配到 {actual}%，放大窗口可恢复。", $"Fitted to {actual}%. Enlarge the window to restore.") :
            T("同时缩放文字、图标和控件。点击百分比恢复默认。", "Scale text, icons and controls. Click the percentage to reset.");
    }

    static readonly string[] Swatches = { "#3567E4", "#7045D8", "#B93284", "#C73E42", "#B85913", "#137345", "#007C78", "#425971" };
    static string[] ColorNames => English ? new[] { "Blue", "Violet", "Berry", "Coral", "Amber", "Forest", "Teal", "Slate" } :
        new[] { "靛蓝", "紫罗兰", "莓红", "珊瑚红", "琥珀", "松绿", "青碧", "岩灰" };

    FrameworkElement AccentRow()
    {
        void Choose(string hex)
        {
            if (prefs.Accent == hex)
                return;
            prefs.Accent = hex;
            RefreshAppearance();
        }
        var row = Row();
        for (int i = 0; i < Swatches.Length; i++)
        {
            var hex = Swatches[i];
            var label = ColorNames[i] + "  " + hex;
            bool selected = prefs.Accent == hex;
            var dot = Box(selected ? Icon("check", W, 17) : null, hex, 20);
            dot.Width = dot.Height = 26;
            var rim = Box(dot, Clear, 24, 3, selected ? Purple : Clear);
            rim.BorderThickness = new Thickness(2);
            var pick = ButtonEl(rim, () => Choose(hex), label, Clear, 1, 2);
            AutomationProperties.SetItemStatus(pick, selected ? T("已选择", "Selected") : "");
            row.Children.Add(Pad(pick, 0, 0, 6));
        }
        var custom = ButtonEl(Row(Dot(prefs.Accent, 12), Pad(Txt(prefs.Accent, 12, Ink, true), 7), Pad(Icon("edit", Sub, 14), 9)), () =>
        {
            var initial = UiStyle.Decode(prefs.Accent);
            using var chooser = new Forms.ColorDialog { FullOpen = true, AnyColor = true, Color = System.Drawing.Color.FromArgb(initial.R, initial.G, initial.B) };
            if (chooser.ShowDialog(new NativeOwner(new System.Windows.Interop.WindowInteropHelper(this).Handle)) == Forms.DialogResult.OK)
                Choose($"#{chooser.Color.R:X2}{chooser.Color.G:X2}{chooser.Color.B:X2}");
        }, T("自定义主题色", "Custom accent"), Card, 10, 8);
        custom.BorderBrush = B(Line);
        custom.BorderThickness = new Thickness(1);
        return Col("* a", row, custom);
    }
    sealed class NativeOwner : Forms.IWin32Window
    {
        public IntPtr Handle
        {
            get;
        }
        public NativeOwner(IntPtr handle)
        {
            Handle = handle;
        }
    }

    FrameworkElement StyleCards()
    {
        var grid = new UniformGrid { Columns = 3, Rows = 1, Margin = Sp(-6, 0, -6) };
        var keys = new[] { "classic", "soft", "flat" };
        var words = new[] { T("经典", "Classic"), T("柔和", "Soft"), T("简约", "Minimal") };
        for (int i = 0; i < 3; i++)
        {
            var name = keys[i];
            bool active = prefs.Look == name;
            double radius = i == 0 ? 6 : i == 1 ? 13 : 2;
            Border Block(string color, double width, double height)
            {
                var v = Box(null, color, 0);
                v.CornerRadius = new CornerRadius(Math.Min(radius, height / 2));
                v.Height = height;
                if (width > 0)
                    v.Width = width;
                v.HorizontalAlignment = width > 0 ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
                return v;
            }
            var navBar = Stack(Block(i == 1 ? Purple : Sub, 16, 4), Pad(Block(ActionColor, 20, 4), 0, 6), Pad(Block(Dim, 12, 4), 0, 6));
            var canvas = Box(Col("27 *", Mid(navBar), Mid(Stack(
                Block(i == 0 ? Purple : i == 1 ? UiStyle.Hex(UiStyle.HeroEnd) : Sub, 0, 11),
                Pad(Col("* 6 *", Block(Card, 0, 14), new Grid(), Block(Card, 0, 14)), 0, 6)))),
                i == 1 ? Tint : i == 0 ? Light : UiStyle.Soft, 0, 10);
            canvas.CornerRadius = new CornerRadius(radius);
            var check = active ? Icon("check", Purple, 16) : new Viewbox { Width = 16 };
            var nameRow = Col("* a", Txt(words[i], 13, active ? Purple : Ink, true), check);
            var button = ButtonEl(Stack(canvas, Pad(nameRow, 3, 8, 3)), () =>
            {
                if (prefs.Look == name)
                    return;
                prefs.Look = name;
                RefreshAppearance();
            }, words[i], active ? Tint : Card, 10, 10);
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.BorderBrush = B(active ? Purple : Line);
            button.BorderThickness = new Thickness(active ? 1.6 : 1);
            AutomationProperties.SetItemStatus(button, active ? T("当前风格", "Selected") : "");
            grid.Children.Add(Pad(button, 6, 0, 6));
        }
        return grid;
    }
    FrameworkElement ScaleButtons(string title, int value, int min, int max, Action<int> change)
    {
        Button Step(string glyph, int amount)
        {
            var tip = (amount < 0 ? T("减小", "Decrease ") : T("增大", "Increase ")) + title;
            var b = ButtonEl(Txt(glyph, 18, Ink), () => change(value + amount), tip, Clear, 0, 0);
            b.Width = 36;
            b.Height = 32;
            b.IsEnabled = amount < 0 ? value > min : value < max;
            return b;
        }
        var middle = ButtonEl(Txt($"{value}%", 13, Purple, true), () => change(100), T("还原为 100%", "Reset to 100%"), Card, 5, 4);
        middle.Width = 74;
        middle.Height = 32;
        return Box(Row(Step("−", -5), middle, Step("+", 5)), Light, 9, 3);
    }
    FrameworkElement FontLauncher()
    {
        var name = string.IsNullOrEmpty(prefs.FontName) ? T("系统默认", "System default") : prefs.FontName;
        var current = UiStyle.Installed.FirstOrDefault(f => f.Source == prefs.FontName);
        if (current != null)
            name = UiStyle.FontLabel(current);
        var button = ButtonEl(Col("* a", Txt(name, 13, Ink, true), Pad(Icon("next", Sub, 14), 9)), ChooseFont, T("选择系统字体", "Choose installed font"), Card, 12, 9);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.BorderThickness = new Thickness(1);
        button.BorderBrush = B(Line);
        button.Width = 224;
        return button;
    }
    void ChooseFont()
    {
        var pop = SessionPopup(T("选择字体", "Choose font"));
        string? chosen = null;
        pop.Content = FontPicker(selected => { chosen = selected; pop.DialogResult = selected != null; });
        if (pop.ShowDialog() == true && chosen != null && chosen != prefs.FontName)
        {
            prefs.FontName = chosen;
            RefreshAppearance();
        }
    }
    FrameworkElement FontPicker(Action<string?> done)
    {
        var filter = new TextBox
        {
            Height = 35,
            Padding = Sp(9, 4, 9),
            VerticalContentAlignment = VerticalAlignment.Center,
            Foreground = B(Ink),
            Background = B(Card),
            BorderBrush = B(Line),
            CaretBrush = B(Ink)
        };
        AutomationProperties.SetName(filter, T("按字体名称搜索", "Search font names"));
        var list = new ListBox
        {
            Height = 236,
            BorderBrush = B(Line),
            Foreground = B(Ink),
            Background = B(Card),
            Padding = new Thickness(5),
            DisplayMemberPath = "Label",
            FontSize = 14
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var sample = Txt("Codex   用量监测    123,456.78   92%", 18, Ink, true);
        var labels = UiStyle.Installed.Select(f => new FontChoice(f.Source, UiStyle.FontLabel(f))).ToList();
        labels.Insert(0, new FontChoice("", T("系统默认", "System default")));
        void Submit()
        {
            if (list.SelectedItem is FontChoice choice)
                done(choice.Source);
        }
        var save = ActionButton(T("应用字体", "Apply font"), Submit, "check", true);
        save.IsDefault = true;
        list.SelectionChanged += (_, _) =>
        {
            var current = list.SelectedItem as FontChoice;
            sample.FontFamily = string.IsNullOrEmpty(current?.Source) ? UiStyle.DefaultFont : new FontFamily(current.Source + ", Segoe UI, Microsoft YaHei UI");
            save.IsEnabled = current != null;
        };
        list.MouseDoubleClick += (_, e) => { if (ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) is ListBoxItem) Submit(); };
        void Fill()
        {
            var key = filter.Text.Trim();
            var options = labels.Where(c => c.Source.Contains(key, StringComparison.OrdinalIgnoreCase) || c.Label.Contains(key, StringComparison.OrdinalIgnoreCase)).ToList();
            list.ItemsSource = options;
            list.SelectedItem = options.Find(c => c.Source == prefs.FontName) ?? options.FirstOrDefault();
            if (list.SelectedItem != null)
                list.ScrollIntoView(list.SelectedItem);
        }
        filter.TextChanged += (_, _) => Fill();
        Fill();
        var view = Stack(Txt(T("选择字体", "Choose font"), 18, Ink, true),
            Pad(PrefNote(T("搜索本机字体，可输入中文或英文名称。", "Search installed fonts by name.")), 0, 7),
            Pad(filter, 0, 12), Pad(list, 0, 10), Pad(Box(sample, Light, 9, 14), 0, 12),
            Pad(Col("* a a", new Grid(), ActionButton(T("取消", "Cancel"), () => done(null)), Pad(save, 9)), 0, 18));
        view.Width = 414;
        view.Loaded += (_, _) => filter.Focus();
        return Pad(view, 22, 19, 22, 20);
    }
    sealed record FontChoice(string Source, string Label);

    FrameworkElement AppearancePage()
    {
        var mode = Switcher(new[] { T("浅色", "Light"), T("深色", "Dark"), T("跟随系统", "System") },
            prefs.FollowSystem ? 2 : Dark ? 1 : 0, i =>
            {
                prefs.FollowSystem = i == 2;
                if (i != 2)
                    prefs.Dark = i == 1;
                else
                    systemDark = ReadTheme();
                RefreshAppearance();
            });
        var header = PrefHeading(T("主题与配色", "Theme and accent"), "sun", mode);
        var paint = PanelCard(Stack(header, Pad(StyleCards(), 0, 14), Pad(Col("a *", Pad(Txt(T("主题色", "Accent"), 13.5, Ink, true), 0, 0, 23), AccentRow()), 0, 14)), 20);
        var material = Switcher(new[] { T("纯色", "Solid"), T("云母", "Mica"), T("亚克力", "Acrylic") },
            prefs.Material == "mica" ? 1 : prefs.Material == "acrylic" ? 2 : 0, index =>
            {
                prefs.Material = new[] { "solid", "mica", "acrylic" }[index];
                RefreshAppearance();
            });
        var surface = PanelCard(Col("* a", Pad(Stack(Txt(T("窗口材质", "Window material"), 15, Ink, true),
            Pad(PrefNote(MaterialStatus), 0, 5)), 0, 0, 18), Mid(material)), 20);
        var previewText = Txt(T("文字预览   Codex  ·  12,345 Token", "Text preview   Codex  ·  12,345 tokens"), 14, Purple, true);
        var type = Stack(PrefHeading(T("字体与缩放", "Font and scale"), "bars", End(previewText)),
            Setting(T("界面字体", "Interface font"), T("从这台电脑已安装的字体中选择。", "Choose a font installed on this PC."), FontLauncher()),
            Divider(),
            Setting(T("文字大小", "Text size"), T("只调整主窗口文字。悬浮窗可单独缩放。", "Change text only. Floating window zoom is separate."),
                ScaleButtons(T("文字大小", "text size"), prefs.TextPercent, 90, 120, v => { prefs.TextPercent = v; RefreshAppearance(); })), Divider());
        scaleNote = PrefNote("");
        ShowEffectiveScale();
        type.Children.Add(Pad(Col("* a", Pad(Mid(Stack(Txt(T("界面缩放", "Interface zoom"), 13.5, Ink, true), Pad(scaleNote, 0, 4))), 0, 0, 12),
            Mid(ScaleButtons(T("界面缩放", "interface zoom"), prefs.UiPercent, 85, 140, ChangeScale))), 0, 14, 0, 5));
        return Stack(paint, Pad(surface, 0, 18), Pad(PanelCard(type, 20), 0, 18));
    }
}
