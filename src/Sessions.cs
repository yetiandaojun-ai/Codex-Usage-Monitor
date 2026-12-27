using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Collections.Generic;
namespace UsageDesk;
public partial class Dashboard
{
    record Session(string Id, string Title, string Alias, string Project, bool Agent, List<Entry> Items, Totals Sum);
    string query = "";
    string? inspect, focusName;
    Func<Entry, bool>? focusGroup;
    int filter, detailPage, sessionKeyIndex;
    bool sessionAscending, requestAscending, sessionNet, requestNet;
    double savedListOffset;
    // Navigation from the overview always opens its metric in descending order.
    int order
    {
        get => sessionKeyIndex; set
        {
            sessionNet = value == 4;
            sessionKeyIndex = value;
            sessionAscending = false;
        }
    }
    Action? sessionRefresh;
    TextBox? sessionSearch;
    int requestOrder, requestPage;
    const int SizePage = 9, RequestsPerPage = 8;
    void EnterSession(string id)
    {
        savedListOffset = fromOverviewDetail ? 0 : scroller.VerticalOffset;
        inspect = id;
        requestPage = 0;
        Render(true);
    }
    void ReturnToList()
    {
        if (ReturnFromOverviewDetail())
            return;
        inspect = null;
        Render(true);
        scroller.ScrollToVerticalOffset(savedListOffset);
    }
    void SetSessionNet(bool net)
    {
        if (sessionNet == net)
            return;
        sessionNet = net;
        if (order is 0 or 4)
        {
            sessionKeyIndex = net ? 4 : 0;
            detailPage = 0;
        }
        Render(true);
    }
    void SetRequestNet(bool net)
    {
        if (requestNet == net)
            return;
        requestNet = net;
        if (requestOrder is 2 or 3)
        {
            requestOrder = net ? 3 : 2;
            requestPage = 0;
        }
        Render(true);
    }
    Border TokenMode(bool net, Action<bool> change)
    {
        var switcher = Switcher(new[] { T("总 Token", "Total"), T("净 Token", "Net") }, net ? 1 : 0, i => change(i == 1), true);
        return Tip(switcher, T("净 Token 为非缓存输入加输出。按 Token 排序时，切换后会按新指标重新排序。", "Net tokens are uncached input plus output. Sorting by tokens follows this selection."));
    }
    static string SpeedKey(Entry x) => x.Tier switch
    {
        "priority" or "fast" => "fast",
        "ultrafast" => "ultrafast",
        "default" or "standard" => "standard",
        "auto" or "" => "auto",
        _ => "unknown"
    };
    static string Speed(Entry x) => SpeedKey(x) switch { "fast" => "Fast", "ultrafast" => "Ultrafast", "standard" => T("标准", "Standard"), "auto" => T("默认", "Default"), _ => T("未知", "Unknown") };
    static bool IsFast(Entry x) => x.Tier is "priority" or "fast" or "ultrafast";
    static string Effort(Entry e) => e.Effort == "xhigh" ? "XHigh" : e.Effort.Length < 1 ? T("默认", "Default") : char.ToUpperInvariant(e.Effort[0]) + e.Effort[1..];
    string Label(Entry e) => e.Agent ? T("子代理", "Agent") : T("主会话", "Main");
    static string Alias(string s) => s.Length >= 6 ? s[..6] : T("未命名", "Unnamed");
    string GroupBack => backPage switch { 5 => T("回到当天", "Back to day"), 0 => T("回到趋势", "Back to trend"), 2 => T("回到费用", "Back to costs"), _ => T("清除条件", "Clear filter") };
    IEnumerable<Entry> ScopedRows() => focusGroup == null ? range : range.Where(focusGroup);
    // A resumed session can span projects and sources. Only a title/ID match
    // selects the full session; project, role and model matches are per row.
    internal static List<Entry> FilterRequests(List<Entry> items, string title, string alias, bool showProjects, int role, string query)
    {
        string term = query.Trim();
        bool prefix = term.StartsWith("model:", StringComparison.OrdinalIgnoreCase);
        bool explicitModel = prefix || term.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase);
        if (prefix)
        {
            term = term[6..].Trim();
            if (term.Length == 0)
                return new();
        }
        bool Match(string s) => s.Contains(term, StringComparison.OrdinalIgnoreCase);
        bool sessionMatch = term.Length == 0 || !explicitModel && (Match(title) || Match(alias) ||
            term.Equals("S-" + alias, StringComparison.OrdinalIgnoreCase));
        if (role == 0 && sessionMatch)
            return items;
        return items.Where(row => (role == 0 || row.Agent == (role == 2)) &&
            (sessionMatch || Match(row.Model) || (!explicitModel && showProjects && Match(row.Project)))).ToList();
    }
    List<Session> Matches(List<Session> input)
    {
        var list = new List<Session>();
        foreach (var session in input)
        {
            var matched = FilterRequests(session.Items, session.Title, session.Alias, prefs.ShowTitles, filter, query);
            if (matched.Count == session.Items.Count)
            {
                list.Add(session);
                continue;
            }
            if (matched.Count > 0)
                list.Add(BuildSession(session.Id, matched));
        }
        decimal? Key(Session s) => order switch
        {
            1 => s.Sum.Calls == s.Sum.Unpriced ? null : s.Sum.Cash,
            2 => s.Sum.Latest,
            3 => s.Sum.Calls,
            4 => s.Sum.Net,
            5 => (decimal?)s.Sum.Hit,
            _ => s.Sum.All
        };
        return list.OrderBy(s => Key(s) == null).ThenBy(s => sessionAscending ? Key(s) : -Key(s)).ThenBy(s => s.Id).ToList();
    }
    void CommitRows(List<Entry> items)
    {
        exportList = items;
        stats = Totals.Sum(items, tariff, Now, 0);
    }
    Session BuildSession(string id, List<Entry> items)
    {
        var first = items[0];
        string alias = Alias(id);
        var project = prefs.ShowTitles ? first.Project : "";
        var title = prefs.ShowTitles && titles.TryGetValue(id, out var a) ? a : Label(first) + "  " + alias;
        return new Session(id, title, alias, project, first.Agent, items, Totals.Sum(items, tariff, Now, 0));
    }
    List<Session> Groups(IEnumerable<Entry> entries) =>
        entries.GroupBy(r => r.SessionKey).Select(k => BuildSession(k.Key, k.ToList())).ToList();

    TextBlock MarkTerm(string value, double size, string color, bool bold = false)
    {
        var text = Txt(value, size, color, bold);
        string term = query.Trim();
        if (term == "" || page != 1)
            return text;
        int pos = value.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        if (pos < 0)
            return text;
        text.Inlines.Clear();
        text.Inlines.Add(new Run(value[..pos]));
        text.Inlines.Add(new Run(value.Substring(pos, term.Length)) { Background = B(Tint), Foreground = B(Purple), FontWeight = FontWeights.SemiBold });
        text.Inlines.Add(new Run(value[(pos + term.Length)..]));
        return text;
    }
    Grid SessionName(Session s)
    {
        var tag = Mid(Box(Icon(s.Agent ? "bot" : "chat", s.Agent ? Teal : Purple, 16), s.Agent ? Aqua : Tint, 9, 7));
        tag.HorizontalAlignment = HorizontalAlignment.Left;
        string role = s.Agent ? T("子代理", "Agent") : T("主会话", "Main");
        string sub = s.Project;
        if (prefs.ShowTitles && s.Title != role + "  " + s.Alias)
            sub = string.IsNullOrWhiteSpace(sub) ? role + "  ·  " + s.Alias : sub + "  ·  " + s.Alias;
        var title = MarkTerm(s.Title, 13.2, Ink, true);
        UIElement name = string.IsNullOrWhiteSpace(sub) ? title : Mid(Stack(title, Pad(MarkTerm(sub, 12, Sub), 0, 2)));
        return Tip(Col("40 *", tag, name), s.Title + (sub.Length == 0 ? "" : "\n" + sub));
    }
    Border InputBox(TextBox t, string? glyph = null)
    {
        t.Background = Brushes.Transparent;
        t.CaretBrush = B(Ink);
        t.Foreground = B(Ink);
        t.BorderThickness = new Thickness();
        t.VerticalContentAlignment = VerticalAlignment.Center;
        t.FontSize = 13 * UiStyle.TextScale;
        t.Height = Math.Ceiling(30 * Math.Max(1, UiStyle.TextScale));
        var border = Box(glyph == null ? t : Col("24 *", Icon(glyph, Sub, 16), t), Card, 8, 0, Line);
        border.Padding = Sp(9, 1, 8, 1);
        t.GotKeyboardFocus += (_, _) => border.BorderBrush = B(Purple);
        t.LostKeyboardFocus += (_, _) => border.BorderBrush = B(Line);
        return border;
    }
    TextBox? pageField;
    bool PageNumber(int pageNumber, int pages) => pageNumber >= 1 && pageNumber <= pages;
    FrameworkElement InlinePage(int index, int pages, Action<int> change)
    {
        var normal = (index + 1).ToString();
        var field = pageField = new TextBox
        {
            Text = normal,
            MaxLength = 7,
            Width = 18 + pages.ToString().Length * 8 * UiStyle.TextScale,
            FontSize = 13 * UiStyle.TextScale,
            Height = Math.Max(25, 24 * UiStyle.TextScale),
            FontWeight = FontWeights.SemiBold,
            Foreground = B(Purple),
            Background = Brushes.Transparent,
            CaretBrush = B(Ink),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(1, 0, 1, 0),
            TextAlignment = TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var frame = Box(field, Tint, 6, 0, Tint);
        string invalidPage = T($"请输入 1 至 {pages} 的页码", $"Enter a page from 1 to {pages}");
        void ClearError()
        {
            if (notice == invalidPage && noticeUntil > 0)
            {
                noticeUntil = 0;
                UpdateStatus();
            }
        }
        AutomationProperties.SetName(field, T("目标页码", "Go to page"));
        Tip(field, T($"输入 1 到 {pages}，回车跳转，Esc 取消", $"Enter a page from 1 to {pages}. Press Enter to jump or Esc to cancel."));
        field.GotKeyboardFocus += (_, _) => { field.SelectAll(); frame.BorderBrush = B(Purple); };
        field.PreviewMouseLeftButtonDown += (_, e) => { if (!field.IsKeyboardFocusWithin) { e.Handled = true; field.Focus(); } };
        field.LostKeyboardFocus += (_, _) => { field.Text = normal; frame.BorderBrush = B(Tint); ClearError(); };
        field.TextChanged += (_, _) =>
        {
            bool valid = int.TryParse(field.Text, out var n) && PageNumber(n, pages);
            frame.BorderBrush = B(valid ? Purple : Warm);
            if (valid)
                ClearError();
        };
        field.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                field.Text = normal;
                Keyboard.ClearFocus();
                return;
            }
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            if (!int.TryParse(field.Text, out var n) || !PageNumber(n, pages))
            {
                Notify(invalidPage);
                field.SelectAll();
                return;
            }
            Keyboard.ClearFocus();
            if (n != index + 1)
                change(n - 1);
        };
        return Pad(Row(frame, Pad(Txt("/ " + pages, 12.5, Sub, true), 5)), 3, 0, 3);
    }
    Action PreservePageDraft(bool force)
    {
        var old = pageField;
        if (force || old == null || !old.IsKeyboardFocusWithin)
            return () => { };
        string text = old.Text;
        int start = old.SelectionStart, len = old.SelectionLength;
        return () =>
        {
            if (pageField == old || pageField == null)
                return;
            var next = pageField;
            next.Loaded += (_, _) =>
            {
                if (pageField != next || !IsActive || (Keyboard.FocusedElement is TextBox other && other != old && other != next))
                    return;
                if (next.Focus())
                {
                    next.Text = text;
                    next.Select(start, len);
                }
            };
        };
    }
    FrameworkElement Pager(int count, ref int pageNo, Action<int> change, int size = SizePage)
    {
        int pages = Math.Max(1, (count + size - 1) / size);
        int index = pageNo = Math.Clamp(pageNo, 0, pages - 1);
        var prev = Tool("back", T("上一页", "Previous page"), () => change(index - 1));
        prev.IsEnabled = index > 0;
        var next = Tool("next", T("下一页", "Next page"), () => change(index + 1));
        next.IsEnabled = index < pages - 1;
        if (pages == 1)
        {
            pageField = null;
            return Txt(T("共 1 页", "1 page"), 12, Sub);
        }
        var jump = InlinePage(index, pages, change);
        if (pages <= 10)
            return Row(prev, jump, next);
        var first = ButtonEl(Txt(T("首页", "First"), 12, Sub), () => change(0), T("第一页", "First page"), Clear, 4, 4);
        first.IsEnabled = index > 0;
        var last = ButtonEl(Txt(T("末页", "Last"), 12, Sub), () => change(pages - 1), T("最后一页", "Last page"), Clear, 4, 4);
        last.IsEnabled = index < pages - 1;
        return Row(first, prev, jump, next, last);
    }
    Window SessionPopup(string caption)
    {
        var dialog = new Window
        {
            Owner = this,
            Title = caption,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.WidthAndHeight,
            Background = B(Bg),
            ShowInTaskbar = false,
            FontFamily = UiStyle.Font,
            UseLayoutRounding = true
        };
        dialog.Resources.MergedDictionaries.Add(Resources);
        ScaleDialog(dialog);
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.DialogResult = false; };
        return dialog;
    }
    // Header arrows indicate the active sort. Inactive columns remain focusable.
    FrameworkElement SortColumn(string label, int index, int current, bool ascending, Action<int> change, bool left = false)
    {
        bool on = index == current;
        string fg = on ? Purple : Sub;
        var arrows = Txt(on ? ascending ? "↑" : "↓" : "↕", 13, on ? Purple : Dim, on);
        var caption = Txt(label, 12, fg, on);
        caption.TextTrimming = TextTrimming.None;
        var fitted = new Viewbox
        {
            Child = Row(caption, Pad(arrows, 2)),
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            VerticalAlignment = VerticalAlignment.Center
        };
        var state = on ? ascending ? T("升序", "ascending") : T("降序", "descending") : T("未排序", "unsorted");
        // Reserve a gutter inside each column. The label and its arrow scale
        // as one unit before either can collide with an adjacent header.
        fitted.Margin = left ? Sp(0, 0, 7) : Sp(8, 0, 0);
        var button = ButtonEl(fitted, () => change(index), label + " · " + state + T("，点击改为", ". Click to sort ") + (on && !ascending ? T("升序", "ascending") : T("降序", "descending")), Clear, 0, 4);
        AutomationProperties.SetItemStatus(button, state);
        button.HorizontalContentAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        return button;
    }
    void SortSessions(int index)
    {
        if (index == order)
            sessionAscending = !sessionAscending;
        else
        {
            sessionKeyIndex = index;
            sessionAscending = false;
        }
        if (index is 0 or 4)
            sessionNet = index == 4;
        detailPage = 0;
        Render(true);
    }
    void SortRequests(int index)
    {
        requestAscending = index == requestOrder && !requestAscending;
        if (index is 2 or 3)
            requestNet = index == 3;
        requestOrder = index;
        requestPage = 0;
        Render(true);
    }
    static string TotalText(long n) => n.ToString("N0", US) + T(" Token", n == 1 ? " token" : " tokens");

    FrameworkElement Sessions()
    {
        var root = Stack();
        if (zoomStart != null || focusGroup != null)
        {
            var prompt = focusName ?? ((backPage == 5 ? T("按日查看   ", "Daily   ") : T("趋势时段   ", "Trend   ")) + DateLabel(zoomStart ?? from) + " — " + DateLabel((zoomEnd ?? to) - 1));
            var banner = Col("* a", Tip(Txt(prompt, 13, Purple, true), prompt), ButtonEl(Row(Icon("back", Purple, 14), Pad(Txt(GroupBack, 12, Purple, true), 4)), BackFromGroup, GroupBack));
            root.Children.Add(Pad(Box(banner, Tint, 9, 6), 0, 0, 0, 10));
        }
        var raw = Groups(ScopedRows());
        if (inspect != null)
        {
            var match = Matches(raw).FirstOrDefault(g => g.Id == inspect);
            if (match != null)
            {
                CommitRows(match.Items);
                root.Children.Add(Detail(match));
                return root;
            }
            CommitRows(new());
            root.Children.Add(ActionButton(fromOverviewDetail ? T("返回概览", "Overview") : T("返回列表", "Sessions"), ReturnToList, "back"));
            root.Children.Add(Pad(Empty(T("所选时段内已无此会话的请求，导出已暂停。", "No requests in this session for the selected period. Export is disabled.")), 0, 14));
            return root;
        }
        var search = sessionSearch = new TextBox { Text = query };
        AutomationProperties.SetName(search, T("搜索会话", "Search sessions"));
        var wrap = Tip(InputBox(search, "search"), T("按会话编号或模型搜索。输入 model:astra 可仅匹配模型。按 Esc 清除关键词。", "Search by session ID or model. Use model:astra to match models only. Esc clears the search."));
        var ph = Txt(prefs.ShowTitles ? T("搜索标题、项目、编号或模型", "Title, project, ID or model") : T("搜索会话编号或模型", "Session ID or model"), 12.5, Sub);
        ph.IsHitTestVisible = false;
        ph.Margin = Sp(36, 0, Math.Max(68, 66 * UiStyle.TextScale));
        var holder = new Grid();
        holder.Children.Add(wrap);
        holder.Children.Add(ph);
        var keycap = End(Pad(Chip("Ctrl + F", Sub, Light), 0, 0, 7));
        keycap.IsHitTestVisible = false;
        holder.Children.Add(keycap);
        var clear = Tool("close", T("清空搜索", "Clear search"), () => { search.Clear(); search.Focus(); });
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        holder.Children.Add(clear);
        search.Margin = Sp(0, 0, 20);
        var listHost = new Border();
        void ClearAll()
        {
            if (filter == 0)
            {
                search.Clear();
                search.Focus();
                return;
            }
            filter = 0;
            detailPage = 0;
            query = "";
            Render(true);
        }
        void Fill()
        {
            ph.Visibility = keycap.Visibility = query.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            clear.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            var list = Matches(raw);
            CommitRows(list.SelectMany(g => g.Items).OrderBy(x => x.Time).ToList());
            var total = stats;
            var panel = Stack();
            bool active = filter != 0 || query.Trim().Length > 0;
            var counter = Txt(T($"{N(list.Count)} 个会话", list.Count == 1 ? "1 session" : $"{N(list.Count)} sessions"), 15, Ink, true);
            string tokenSummary = sessionNet ? T("净 " + Num(total.Net) + " Token", Num(total.Net) + " net tokens") : T(Num(total.All) + " Token", Num(total.All) + " tokens");
            var totals = Tip(Txt($"{N(total.Calls)}" + T(" 次请求", total.Calls == 1 ? " call" : " calls") + $"   ·   {tokenSummary}   ·   {Cash(total)}", 12.5, Sub),
                TotalText(total.All) + T("\n扣除缓存后 ", "\nNet ") + TotalText(total.Net) + "\n" + Cash(total));
            var pager = Pager(list.Count, ref detailPage, i => { detailPage = i; Fill(); });
            var controls = Row();
            if (active)
                controls.Children.Add(Pad(ButtonEl(Txt(T("清除筛选", "Clear"), 12, Purple, true), ClearAll, T("清除搜索和来源筛选", "Clear search and source filters"), Tint, 9, 5), 0, 0, 8));
            if (list.Count > 0)
                controls.Children.Add(pager);
            var summary = Col("a * a", counter, Pad(totals, 14, 0, 5), controls);
            summary.Height = 32;
            panel.Children.Add(summary);
            const string spec = "2.1* 1.16* .74* .99* .91* 1.06* 22";
            FrameworkElement Title(string title, int key) => SortColumn(title, key, order, sessionAscending, SortSessions);
            panel.Children.Add(HeadRow(Col(spec, Txt(T("会话", "Session"), 12, Sub), Title(T("最近活跃", "Last active"), 2), Title(T("请求数", "Calls"), 3),
                Title(sessionNet ? T("净 Token", "Net") : T("总 Token", "Total"), sessionNet ? 4 : 0), Title(T("命中率", "Hit rate"), 5), Title(T("API 等值", "USD"), 1), new Grid())));
            if (list.Count == 0)
            {
                var msg = query.Trim().Equals("model:", StringComparison.OrdinalIgnoreCase) ? T("请在 model: 后输入模型名称", "Enter a model name after model:") :
                    active ? T("未找到匹配的会话", "No matching sessions") : T("当前时段暂无会话", "No sessions in this period");
                var tip = active ? T("尝试更换关键词或清除筛选", "Try a different search or clear the filters.") : T("试试切换统计时段", "Try a different time range.");
                var empty = Stack(Icon("search", Sub, 24), Pad(Txt(msg, 14, Ink, true), 0, 10), Pad(Txt(tip, 12, Sub), 0, 4));
                empty.HorizontalAlignment = HorizontalAlignment.Center;
                panel.Children.Add(Pad(empty, 0, 64, 0, 64));
            }
            int count = 0;
            foreach (var s in list.Skip(detailPage * SizePage).Take(SizePage))
            {
                var t = s.Sum;
                var val = sessionNet ? t.Net : t.All;
                var tok = Tip(End(Txt(Num(val), 13, order == 0 || order == 4 ? Purple : Ink, true)), TotalText(t.All) + T("\n扣除缓存后 ", "\nNet ") + TotalText(t.Net));
                var hit = Tip(End(Txt(Pct(t.Hit), 12.5, order == 5 ? Purple : Teal, order == 5)), N(t.Cache) + " / " + TotalText(t.Input));
                var recent = Tip(End(Txt(DateLabel(t.Latest), 12.5, order == 2 ? Purple : Sub, order == 2)), t.Latest.Local().ToString("yyyy-MM-dd HH:mm:ss", US));
                var cost = Tip(End(Txt(Cash(t), 13, order == 1 ? Purple : Ink, true)), Converted(t));
                var line = Col(spec, SessionName(s), recent, End(Txt(N(t.Calls), 13, order == 3 ? Purple : Ink, order == 3)), tok, hit, cost, End(Icon("next", Sub, 14)));
                if (count++ > 0)
                    panel.Children.Add(Divider());
                panel.Children.Add(FullRow(line, () => OpenSession(s.Id), T("查看会话 ", "View session ") + s.Alias, Math.Max(50, 46 * UiStyle.TextScale)));
            }
            listHost.Child = PanelCard(panel, 15);
            UpdateStatus();
        }
        var controls = Col("* a a", holder, Pad(Switcher(new[] { T("全部", "All"), T("主会话", "Main"), T("子代理", "Agents") }, filter, i => { if (filter == i) return; filter = i; detailPage = 0; Render(true); }), 12),
            Pad(TokenMode(sessionNet, SetSessionNet), 12));
        sessionRefresh = () => { raw = Groups(ScopedRows()); Fill(); };
        search.TextChanged += (_, _) => { query = search.Text; detailPage = 0; Fill(); };
        root.Children.Add(controls);
        root.Children.Add(Pad(listHost, 0, 16));
        Fill();
        string privacy = prefs.ShowTitles ? T("标题与项目名仅本机可见，导出文件使用匿名编号。", "Titles stay local. Exports use anonymous IDs.") : T("会话使用匿名编号，可在偏好设置中开启本地标题。", "Enable local titles in Settings.");
        root.Children.Add(Pad(Col("* a", Txt(privacy, 12, Sub), Txt(T("点击表头排序，点击行查看请求", "Click a header to sort or a row to inspect."), 12, Sub)), 2, 9, 2));
        return root;
    }

    IEnumerable<Entry> OrderedRequests(Session s)
    {
        if (requestOrder == 0)
            return requestAscending ? s.Items.OrderBy(x => x.Time) : s.Items.OrderByDescending(x => x.Time);
        decimal? Value(Entry x) => requestOrder switch
        {
            1 => tariff.Estimate(x)?.USD,
            2 => x.Total,
            3 => x.Total - x.Cache,
            4 => x.Cache,
            5 => x.Input - x.Cache,
            6 => x.Output,
            7 => x.Reason,
            _ => x.Time
        };
        return s.Items.Select(e => (e, val: Value(e))).OrderBy(r => r.val == null)
            .ThenBy(r => requestAscending ? r.val : -r.val).ThenByDescending(r => r.e.Time).Select(r => r.e);
    }
    static string PreciseUsd(decimal n) => n is > 0 and < .00000001m ? "<$0.00000001" : "$" + n.ToString("0.00######", US);
    void ShowRequest(Entry x)
    {
        var popup = SessionPopup(T("请求明细", "Request details"));
        popup.Content = RequestPanel(x, () => popup.DialogResult = true);
        popup.ShowDialog();
    }
    FrameworkElement RequestPanel(Entry x, Action close)
    {
        var charge = tariff.Estimate(x);
        var detail = Stack();
        var title = Col("* a", Txt(x.Model, 18, Ink, true), Chip(x.Input > tariff.LongThreshold ? T("长上下文", "Long context") : T("短上下文", "Short context")));
        detail.Children.Add(title);
        detail.Children.Add(Pad(Txt(x.Time.Local().ToString("yyyy-MM-dd HH:mm:ss", US) + "   ·   " + Speed(x) + "   ·   " + Effort(x), 13, Sub), 0, 5, 0, 15));
        const string spec = "1.25* 1* 1.12*";
        var receipt = Stack(Col(spec, Txt(T("类别", "Type"), 12, Sub), End(Txt(T("Token", "Tokens"), 12, Sub)), End(Txt(T("API 等值", "Est. USD"), 12, Sub))));
        void LineItem(string title, long amount, decimal? cost, bool highlight = false)
        {
            receipt.Children.Add(Pad(Divider(), 0, 10, 0, 10));
            receipt.Children.Add(Col(spec, Txt(title, 13, Ink, highlight), End(Txt(N(amount), 13, Ink, true)),
                End(Txt(cost.HasValue ? PreciseUsd(cost.Value) : T("未定价", "Unpriced"), 13, highlight ? Purple : Ink, highlight))));
        }
        LineItem(T("缓存读取", "Cache read"), x.Cache, charge?.Cache);
        LineItem(T("非缓存输入", "Uncached input"), x.Input - x.Cache, charge?.Input);
        LineItem(T("输出含推理", "All output"), x.Output, charge?.Output);
        LineItem(T("合计", "Total"), x.Total, charge?.USD, true);
        detail.Children.Add(PanelCard(receipt, 16));
        detail.Children.Add(Pad(Col("* a", Txt(T("净 Token", "Net tokens"), 13, Sub), Txt(N(x.Total - x.Cache), 13, Ink, true)), 4, 13, 4));
        detail.Children.Add(Pad(Col("* a", Txt(T("推理输出", "Reasoning output"), 13, Sub), Txt(N(x.Reason), 13, Ink, true)), 4, 7, 4));
        if (x.Write > 0)
            detail.Children.Add(Pad(Col("* a", Txt(T("非缓存输入中的缓存写入", "Cache writes in uncached input"), 13, Sub), Txt(N(x.Write), 13, Ink, true)), 4, 7, 4));
        string hit = x.Input > 0 ? Pct(100.0 * x.Cache / x.Input) : "—";
        detail.Children.Add(Pad(Col("* a", Txt(T("缓存命中率", "Cache hit rate"), 13, Sub), Txt(hit, 13, Teal, true)), 4, 7, 4));
        var footer = Col("* a", Txt(charge == null ? T("未找到匹配的模型及速度费率", "No rate for this model and speed") : T("模型费用估算约 ", "Estimated cost ≈ ") + Cny(charge.USD), 12.5, Sub), ActionButton(T("关闭", "Close"), close, null, true));
        detail.Children.Add(Pad(footer, 0, 16));
        detail.Width = (English ? 450 : 413) * Math.Max(1, UiStyle.TextScale);
        return Pad(detail, 22, 19, 22, 18);
    }
    UIElement Detail(Session s)
    {
        var t = s.Sum;
        var cb = ActionButton(fromOverviewDetail ? T("返回概览", "Overview") : T("返回列表", "Sessions"), ReturnToList, "back");
        var head = Col("a * a", cb, Pad(SessionName(s), 14, 0, 9), Chip(s.Agent ? T("子代理", "Agent") : T("主会话", "Main"), s.Agent ? Teal : Purple, s.Agent ? Aqua : Tint));
        var cards = Col("* 12 * 12 *",
           Kpi(T("会话 Token", "Session tokens"), Num(t.All), "token", Purple, Tint, Txt(T(N(t.Calls) + " 次请求  ·  输出 " + Num(t.Output), $"{N(t.Calls)} calls  ·  {Num(t.Output)} out"), 12, Sub), TotalText(t.All) + T("\n净用量 ", "\nNet ") + TotalText(t.Net)),
           new Grid(), Kpi(T("输入缓存命中率", "Cache hit rate"), Pct(t.Hit), "pulse", Teal, Aqua, Txt(T("非缓存输入 ", "Uncached ") + Num(t.Input - t.Cache), 12, Sub)),
           new Grid(), Kpi(T("API 等值", "Est. API cost"), Cash(t), "dollar", Purple, Tint, Txt(Converted(t), 12, Sub)));
        var rows = Stack();
        var pager = Pager(s.Items.Count, ref requestPage, i => { requestPage = i; Render(true); }, RequestsPerPage);
        rows.Children.Add(Col("* a", Row(Txt(T("逐笔请求", "Requests"), 15, Ink, true), Pad(TokenMode(requestNet, SetRequestNet), 11)), pager));
        const string spec = "1.0* 1.32* 1.02* 1.09* .77* 1.06* .96* .88* 19";
        bool net = requestNet;
        FrameworkElement Title(string title, int key) => SortColumn(title, key, requestOrder, requestAscending, SortRequests, key == 0);
        rows.Children.Add(HeadRow(Col(spec, Title(T("时间", "Time"), 0), Txt(T("模型 / 速度", "Model / speed"), 12, Sub), Title(T("缓存输入", "Cached"), 4), Title(T("非缓存输入", "Uncached"), 5), Title(T("输出", "Output"), 6), Title(T("其中推理", "Reasoning"), 7), Title(net ? T("净 Token", "Net") : T("总 Token", "Total"), net ? 3 : 2), Title(T("API 等值", "USD"), 1), new Grid())));
        int i = 0;
        foreach (var x in OrderedRequests(s).Skip(requestPage * RequestsPerPage).Take(RequestsPerPage))
        {
            var price = tariff.Estimate(x);
            FrameworkElement Value(string val, int key, string? color = null, bool bold = false) => Pad(End(Mid(new Viewbox
            {
                Child = Txt(val, 13, requestOrder == key ? Purple : color, requestOrder == key || bold),
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly
            })), 7);
            var time = Mid(Stack(Txt(x.Time.Local().ToString("HH:mm:ss", US), 13, requestOrder == 0 ? Purple : Ink, requestOrder == 0), Txt(x.Time.Local().ToString("MM/dd", US), 12, Sub)));
            var mode = Speed(x) + " · " + Effort(x);
            var model = Pad(Mid(Stack(Tip(FitMetric(Txt(x.Model, 12.5, Ink, true)), x.Model), Tip(FitMetric(Txt(mode, 12, IsFast(x) ? Teal : Sub)), mode))), 0, 0, 4);
            var cost = Tip(Value(price == null ? "—" : USD(price.USD), 1, Ink, true), price == null ? T("未定价", "Unpriced") : PreciseUsd(price.USD));
            var line = Col(spec, time, model, Value(N(x.Cache), 4), Value(N(x.Input - x.Cache), 5), Value(N(x.Output), 6), Value(N(x.Reason), 7, Sub), Value(N(net ? x.Total - x.Cache : x.Total), net ? 3 : 2), cost, End(Icon("next", Sub, 14)));
            if (i++ > 0)
                rows.Children.Add(Divider());
            var hint = T(
                (x.Input > tariff.LongThreshold ? "长" : "短") + "上下文 · 共 " + N(x.Total) + " Token\n净用量 " + TotalText(x.Total - x.Cache) + " · 点击查看费用组成",
                (x.Input > tariff.LongThreshold ? "Long" : "Short") + " context · " + TotalText(x.Total) + "\nNet " + TotalText(x.Total - x.Cache) + " · Click for cost details");
            rows.Children.Add(FullRow(line, () => ShowRequest(x), hint, Math.Max(48, 44 * UiStyle.TextScale)));
        }
        return Stack(head, Pad(Rows("128", cards), 0, 16, 0, 16), PanelCard(rows, 16));
    }
}
