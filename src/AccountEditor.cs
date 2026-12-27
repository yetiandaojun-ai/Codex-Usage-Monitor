using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace UsageDesk;

public partial class Dashboard
{
    void EditAccount(AccountProfile profile)
    {
        var dialog = SessionPopup(T("编辑账号备注", "Edit nickname"));
        dialog.Content = AccountEditorContent(profile, null, result => dialog.DialogResult = result);
        if (dialog.ShowDialog() == true)
            AccountChanged();
    }
    void EditOwner(AccountPeriod period)
    {
        if (period.Automatic || period.Conflict || accounts.Matches(period.Window).Any(l => l.Automatic))
        {
            Notify(T("该周期已有登录记录，无法手动调整归属", "This cycle is linked by sign-in and cannot be moved."));
            return;
        }
        var dialog = SessionPopup(T("设置周期归属", "Assign cycle"));
        dialog.Content = AccountEditorContent(null, period, result => dialog.DialogResult = result);
        if (dialog.ShowDialog() == true)
            AccountChanged();
    }

    FrameworkElement AccountEditorContent(AccountProfile? profile, AccountPeriod? period, Action<bool> close)
    {
        if ((profile == null) == (period == null))
            throw new ArgumentException(T("请选择一个账号或周期", "Select one account or cycle."));
        bool rename = profile != null;
        var header = Row(Box(Icon(rename ? "edit" : "people", Purple, 18), Tint, 9, 8),
            Pad(Txt(rename ? T("编辑账号备注", "Edit nickname") : T("设置周期归属", "Assign cycle"), 17, Ink, true), 10));
        var content = Stack(header);
        var hint = AccountNote(rename ? T("备注仅在本机显示，建议使用昵称以保护隐私。", "Use a nickname to keep your identity private. It stays on this device.") : T("仅影响本机的账号统计，不会切换登录账号。", "This changes local totals only. You stay signed in to the same account."));
        content.Children.Add(Pad(hint, 0, 10, 0, 14));

        var message = Txt("", 12.5, Warm);
        message.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Assertive);
        var input = new TextBox
        {
            Text = profile?.Name ?? "",
            FontSize = 14 * FontScale,
            Background = B(Clear),
            Foreground = B(Ink),
            BorderThickness = new Thickness(0),
            CaretBrush = B(Ink),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Height = Math.Max(32, Math.Ceiling(28 * FontScale))
        };
        AutomationProperties.SetName(input, T("账号备注", "Account nickname"));
        var length = Txt("", 12, Sub);
        var frame = Box(Col("* a", Pad(input, 10, 1, 8, 1), Pad(length, 0, 0, 10)), Card, 8, 0, Line);
        var nameBox = Stack(Txt(T("账号备注", "Account nickname"), 13, Ink, true), Pad(frame, 0, 7));
        var cancel = ActionButton(T("取消", "Cancel"), () => close(false));
        var choicesAtOpen = accounts.People.ToDictionary(p => p.Id);
        int? selected = period?.Owner?.Id;
        const int create = -1;
        bool locked = false;
        RadioButton? initial = null;
        Button save = null!;
        save = ActionButton(T("保存", "Save"), Commit, "check", true);
        save.IsDefault = true;

        void Explain(string text, bool block = false)
        {
            message.Text = text;
            if (block)
            {
                locked = true;
                save.IsEnabled = false;
            }
        }
        void Validate()
        {
            if (locked)
                return;
            bool needsName = rename || selected == create;
            nameBox.Visibility = needsName ? Visibility.Visible : Visibility.Collapsed;
            string name = input.Text.Trim();
            int used = AccountLedger.NameLength(name);
            length.Text = used + " / 18";
            string error = "";
            if (needsName)
            {
                if (name.Length == 0)
                    error = input.Text.Length == 0 && !rename ? "" : T("请输入账号备注", "Enter a nickname.");
                else if (used > 18)
                    error = T("备注最多 18 个字符", "Use up to 18 characters.");
                else if (name.Any(char.IsControl))
                    error = T("备注不能包含控制字符", "Remove control characters.");
                else if (!accounts.NameAvailable(name, profile?.Id ?? 0))
                    error = T("这个备注已在使用，请换一个", "This nickname is already taken.");
            }
            Explain(error);
            length.Foreground = B(used > 18 ? Warm : Sub);
            frame.BorderBrush = B(error != "" ? Warm : input.IsKeyboardFocusWithin ? Purple : Line);
            save.IsEnabled = needsName ? name.Length > 0 && error == "" && name != profile?.Name :
                selected.HasValue && selected != period?.Owner?.Id;
        }
        void Commit()
        {
            Validate();
            if (!save.IsEnabled)
                return;
            // Server observations can arrive while a modal editor is open.
            bool ok;
            if (profile != null)
            {
                if (accounts.Find(profile.Id) != profile)
                {
                    Explain(T("账号信息已更新，请关闭后重新打开。", "Account details changed. Reopen this dialog."), true);
                    return;
                }
                ok = accounts.Rename(profile.Id, input.Text.Trim());
            }
            else
            {
                var p = period!;
                var links = accounts.Matches(p.Window);
                if (p.Automatic || p.Conflict || links.Any(l => l.Automatic))
                {
                    Explain(T("该周期已由登录信息确认，请关闭查看。", "This cycle was confirmed by sign-in. Close the dialog to view it."), true);
                    return;
                }
                if (links.Count > 1 || links.FirstOrDefault()?.Owner != p.Owner?.Id)
                {
                    Explain(T("周期归属已变更，请关闭后重新打开。", "The assignment changed. Reopen this dialog."), true);
                    return;
                }
                if (selected is > 0 && (!choicesAtOpen.TryGetValue(selected.Value, out var choice) || accounts.Find(selected.Value) != choice))
                {
                    Explain(T("该账号已变更，请关闭后重新选择。", "The account changed. Reopen this dialog to choose again."), true);
                    return;
                }
                ok = accounts.Assign(p.Window, Math.Max(0, selected!.Value), selected == create ? input.Text.Trim() : null);
            }
            if (!ok)
            {
                Explain(T("未能保存，请关闭后重新打开。", "Could not save. Reopen this dialog and try again."), true);
                return;
            }
            close(true);
        }

        if (period != null)
        {
            var q = period.Window;
            var info = Col("a * a", Chip(PlanLabel(q.Plan)), Pad(Txt(T("预定重置  ", "Reset  ") + DateLabel(q.Reset), 12.5, Sub), 12, 0, 8),
                Txt(T($"已用 {q.Used:0.#}%", $"{q.Used:0.#}% used"), 13, Ink, true));
            content.Children.Add(Pad(PanelCard(info, 11), 0, 0, 0, 15));
            content.Children.Add(Txt(T("选择所属账号", "Select an account"), 13, Ink, true));
            var options = OptionsRow();
            RadioButton AddOption(string title, int value)
            {
                var b = FilterButton(title, title, true, () =>
                {
                    selected = value;
                    Validate();
                    if (value == create && input.IsLoaded)
                        input.Focus();
                });
                b.Margin = new Thickness(3);
                b.MinWidth = 72;
                b.MaxWidth = 362;
                Tip(b, title);
                b.GotKeyboardFocus += (_, _) => b.BringIntoView();
                options.Children.Add(b);
                if (value == selected)
                {
                    b.IsChecked = true;
                    initial = b;
                }
                return b;
            }
            foreach (var p in accounts.People.OrderByDescending(p => p.Id == accountId).ThenBy(p => p.Id))
                AddOption(p.Name + (p.Id == accountId && Active() != null ? T(" · 当前", " · Current") : ""), p.Id);
            var add = AddOption(T("＋ 新建本机账号", "+ New local account"), create);
            if (period.Owner != null)
                AddOption(T("取消归属", "Unassign"), 0);
            if (accounts.People.Count == 0)
                add.IsChecked = true;
            var list = new ScrollViewer
            {
                Content = FilterStrip(options, T("所属账号", "Assigned account")),
                MaxHeight = 144,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false
            };
            content.Children.Add(Pad(list, 0, 9, 0, 14));
            if (period.Automatic || period.Conflict || accounts.Matches(q).Any(l => l.Automatic))
            {
                list.IsEnabled = false;
                Explain(T("该周期已有登录记录，无法手动调整归属。", "This cycle is linked by sign-in and cannot be moved."), true);
            }
        }
        input.TextChanged += (_, _) => Validate();
        input.GotKeyboardFocus += (_, _) => Validate();
        input.LostKeyboardFocus += (_, _) => Validate();
        var errors = Pad(message, 1, 5, 0, 4);
        errors.MinHeight = 20;
        content.Children.Add(nameBox);
        content.Children.Add(errors);
        content.Children.Add(Col("* a a", new Grid(), cancel, Pad(save, 9)));
        content.Width = 414;
        content.Loaded += (_, _) =>
        {
            if (locked)
                return;
            if (rename || selected == create)
            {
                input.Focus();
                input.SelectAll();
            }
            else
                initial?.Focus();
        };
        Validate();
        return Pad(content, 20, 18, 20, 18);
    }
}
