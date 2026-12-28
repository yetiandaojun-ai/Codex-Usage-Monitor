using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace UsageDesk;

sealed partial class Preferences
{
    public Dictionary<string, decimal> MonthlySpend { get; set; } = new();
}

public partial class Dashboard
{
    string? selectedReportMonth;
    MonthData? displayedReportMonth;
    decimal MonthlySpendFor(string month)
    {
        return prefs.MonthlySpend != null && prefs.MonthlySpend.TryGetValue(month, out var fee)
            && fee is > 0 and <= 1000000 ? fee : 0;
    }
    internal static decimal? MonthlyMultiple(MonthData m, decimal fee) =>
        fee <= 0 || m.Calls <= 0 || m.Unpriced > 0 ? null : m.Cost / fee;
    static string MonthlyUSD(MonthData m) => m.Calls == 0 ? "—" :
        m.Unpriced == m.Calls ? T("待定价", "Unpriced") : USD(m.Cost) + (m.Unpriced > 0 ? "*" : "");
    static string MonthlyRatio(MonthData m, decimal fee) => MonthlyMultiple(m, fee) is decimal ratio ?
        (ratio is > 0 and < .01m ? T("<0.01 倍", "<0.01×") : ratio.ToString("0.##", US) + T(" 倍", "×")) : "—";
    static string MonthlyHit(MonthData m) => m.Inputs > 0 ? Pct(100d * m.Cached / m.Inputs) : "—";
    static string MonthlyPeriodMean(MonthData m) => m.Periods > 0 ? Pct(m.Used / m.Periods) : "—";
    static string MonthlyDate(MonthData m, long stamp) =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(stamp), m.Zone).ToString(T("MM/dd HH:mm", "MMM d HH:mm"), US);
    static string MonthlyBasis(MonthData m, decimal usdCny)
    {
        var text = T("归档时区 ", "Archive time zone  ") + m.Zone.Id;
        if (usdCny > 0)
            text += T("  ·  按当前汇率折算  ", "  ·  Current conversion  ") + "1 USD = " + usdCny.ToString("0.0000####", US) + " CNY";
        if (m.MixedRates)
            text += T("  ·  本月包含不同版本的美元费率。", "  ·  Includes multiple USD rate cards.");
        if (m.Partial)
            text += T("  ·  30 天扫描边界日仅覆盖部分时段，数据待核验。", "  ·  The first day in the 30-day window is only partially covered. Totals may be incomplete.");
        return text;
    }
    static string MonthlyRange(MonthData m) => m.First > 0 && m.Last > 0 ? MonthlyDate(m, m.First) + T(" 至 ", " – ") + MonthlyDate(m, m.Last) : T("暂无本机请求", "No local requests");
    internal static string MonthlySummary(MonthData m, decimal fee, decimal usdCny = 0)
    {
        var text = new StringBuilder();
        text.AppendLine(T("Codex 用量月报  ·  ", "Codex monthly usage  ·  ") + m.Month);
        text.AppendLine(T("本机全部账号  ·  ", "All local accounts  ·  ") + MonthlyRange(m));
        text.AppendLine(T($"活跃 {m.Days} 天    请求 {N(m.Calls)} 次", $"Active days  {m.Days}    Requests  {N(m.Calls)}"));
        text.AppendLine(T($"总 Token {N(m.Tokens)}    净 Token {N(m.Tokens - m.Cached)}", $"Total tokens  {N(m.Tokens)}    Net tokens  {N(m.Tokens - m.Cached)}"));
        text.AppendLine(T($"缓存输入 {N(m.Cached)}    非缓存输入 {N(m.Inputs - m.Cached)}", $"Cached input  {N(m.Cached)}    Uncached input  {N(m.Inputs - m.Cached)}"));
        text.AppendLine(T($"输出（含推理）{N(m.Outputs)}    输入缓存命中率 {MonthlyHit(m)}", $"Output including reasoning  {N(m.Outputs)}    Input cache hit rate  {MonthlyHit(m)}"));
        // The card rounds for display. Preserve the underlying decimal for reconciliation with CSV.
        string amount = m.Calls <= 0 || m.Calls == m.Unpriced ? MonthlyUSD(m) :
            "$" + m.Cost.ToString("0.00##########################", US) + (m.Unpriced > 0 ? "*" : "");
        text.AppendLine(T($"API 等值 {amount}    当月订阅支出 {(fee > 0 ? USD(fee) : "未设置")}", $"API equivalent  {amount}    Subscription spend  {(fee > 0 ? USD(fee) : "Not set")}"));
        text.AppendLine(MonthlyBasis(m, usdCny));
        if (usdCny > 0 && m.Calls > m.Unpriced)
        {
            string cny = "¥" + (m.Cost * usdCny).ToString("0.00##########################", US) + (m.Unpriced > 0 ? "*" : "");
            text.AppendLine(T("API 等值约 ", "Approximate API equivalent  ") + cny);
        }
        text.AppendLine(T("API 等值与订阅支出之比  ", "API equivalent / subscription spend  ") + MonthlyRatio(m, fee));
        text.AppendLine(T($"额度周期 {m.Periods} 个    月内末次快照平均已用 {MonthlyPeriodMean(m)}", $"Quota cycles  {m.Periods}    Average used at last reading in month  {MonthlyPeriodMean(m)}"));
        text.AppendLine(T("额度快照可能包含上月和其他设备的消耗。API 等值仅按本机可用记录估算，不代表实际扣款。", "Quota readings may include previous months or other devices. API equivalents estimate the cost of local requests and do not reflect actual charges."));
        if (m.Unpriced > 0)
            text.AppendLine(T($"* {N(m.Unpriced)} 次请求缺少价格，未计入金额，暂停计算倍数。", $"* {N(m.Unpriced)} unpriced requests excluded. Spending ratio unavailable."));
        return text.ToString();
    }
    void SaveMonthlyReport()
    {
        if (displayedReportMonth is not { } m)
        {
            Notify(T("暂时没有可导出的月报", "No monthly report to export"));
            return;
        }
        var ticket = PrepareReportExport();
        if (ticket == null)
            return;
        string snapshot = MonthlySummary(m, MonthlySpendFor(m.Month), tariff.UsdCny);
        if (!string.IsNullOrEmpty(MonthWarning))
            snapshot += MonthWarning + Environment.NewLine;
        var picker = new SaveFileDialog { Title = T("导出匿名月报", "Export anonymized report"), FileName = T("Codex月报-", "Codex-monthly-") + m.Month, Filter = T("文本文件|*.txt", "Text files|*.txt") };
        if (picker.ShowDialog(this) != true || !ConfirmExport(ticket))
            return;
        try
        {
            File.WriteAllText(picker.FileName, snapshot, new UTF8Encoding(true));
            Notify(T($"已导出 {m.Month} 匿名月报", $"Exported anonymized report for {m.Month}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Notify(T("无法写入月报，请检查保存位置", "Cannot save report. Check the destination folder."));
        }
    }
    void EditMonthlyFee(string month)
    {
        var popup = SessionPopup(T("填写月度订阅支出", "Monthly subscription spend"));
        var stored = MonthlySpendFor(month);
        var input = new TextBox
        {
            Text = stored > 0 ? stored.ToString("0.##", US) : "",
            FontSize = 16 * UiStyle.TextScale,
            Height = Math.Max(35, 32 * UiStyle.TextScale),
            MaxLength = 10,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = B(Card),
            Foreground = B(Ink),
            CaretBrush = B(Ink),
            BorderThickness = new Thickness(0)
        };
        AutomationProperties.SetName(input, T("当月所有账号的订阅总支出，美元", "Monthly subscription spend across all accounts in USD"));
        var frame = Box(Col("a *", Pad(Txt("USD", 13, Sub, true), 10, 0, 12), Pad(input, 0, 0, 10)), Card, 8, 0, Line);
        decimal amount = 0;
        var message = Txt("", 12, Sub);
        message.TextWrapping = TextWrapping.Wrap;
        var confirm = ActionButton(T("保存", "Save"), () => popup.DialogResult = true, "check", true);
        confirm.IsDefault = true;
        void Validate()
        {
            bool ok = decimal.TryParse(input.Text.Trim(), NumberStyles.AllowDecimalPoint, US, out amount)
                && amount is >= 0 and <= 1000000 && decimal.Round(amount, 2) == amount;
            confirm.IsEnabled = ok && amount != stored;
            string error = ok || input.Text.Length == 0 ? "" : T("请输入 0 到 1,000,000 之间的金额，最多两位小数。", "Enter 0–1,000,000 with up to 2 decimal places.");
            message.Text = error.Length == 0 ? T("填 0 清除本月金额，不会修改其他月份。", "Enter 0 to clear this month only.") : error;
            message.Foreground = B(error.Length == 0 ? Sub : Warm);
        }
        input.TextChanged += (_, _) => Validate();
        Validate();
        var content = Stack(Txt(month + T("  ·  订阅支出", "  ·  Subscription spend"), 17, Ink, true),
            Pad(AccountNote(T("输入所有账号当月合计支付的美元金额，仅在本机保存。", "Total paid in USD for all accounts. Saved locally.")), 0, 10, 0, 16),
            frame, Pad(message, 1, 8, 0, 17),
            End(Row(ActionButton(T("取消", "Cancel"), () => popup.DialogResult = false), Pad(confirm, 10))));
        content.Width = English ? 422 : 390;
        popup.Content = Pad(content, 20, 19, 20, 19);
        popup.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        if (popup.ShowDialog() != true)
            return;
        prefs.MonthlySpend ??= new();
        if (amount > 0)
            prefs.MonthlySpend[month] = amount;
        else
            prefs.MonthlySpend.Remove(month);
        if (Save())
            Notify(T($"已更新 {month} 的订阅支出", $"Updated subscription spend for {month}"));
        Render(false);
    }

    // Resolve only the owner. AccountLedger.Periods would substitute the latest
    // account reading and filter out old cycles before we could select the month.
    internal static int MonthlyOwner(Limit reading, AccountLedger ledger)
    {
        var owners = ledger.Matches(reading).Select(l => l.Owner).Distinct().ToArray();
        return owners.Length switch
        {
            0 => 0,
            1 => owners[0],
            _ => -1
        };
    }

    FrameworkElement MonthlyReport()
    {
        var months = MonthHistory().OrderByDescending(m => m.Month, StringComparer.Ordinal).ToList();
        displayedReportMonth = null;
        monthExport!.IsEnabled = months.Count > 0;
        if (months.Count == 0)
            return Empty(string.IsNullOrEmpty(MonthWarning) ? T("本机尚未记录月度用量。完成请求后会自动汇总。", "Monthly totals appear after your first local request.") : MonthWarning);
        var index = Math.Max(0, months.FindIndex(m => m.Month == selectedReportMonth));
        var m = displayedReportMonth = months[index];
        var fee = MonthlySpendFor(m.Month);
        if (monthView is { } published)
            displayedReportTicket = CaptureExport(Array.Empty<Entry>(), published.Revision, published);
        void Select(int i)
        {
            if (i < 0 || i >= months.Count || i == index)
                return;
            selectedReportMonth = i == 0 ? null : months[i].Month;
            Render(true);
        }
        var older = Tool("back", T("上一份月报", "Previous report"), () => Select(index + 1));
        older.IsEnabled = index < months.Count - 1;
        var newer = Tool("next", T("下一份月报", "Next report"), () => Select(index - 1));
        newer.IsEnabled = index > 0;
        var title = Row(older, Pad(Txt(m.Month, 17, Ink, true), 8, 0, 8), newer, Pad(Chip(m.Month == TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(Now), m.Zone).ToString("yyyy-MM", US) ? T("本月累计", "To date") : T("历史月报", "Past month")), 8));
        if (index > 0)
            title.Children.Add(Pad(ButtonEl(Txt(T("回到最新", "Latest"), 12.5, Purple, true), () => Select(0), T("回到最新月报", "Go to latest report"), Clear, 6, 4), 9));
        var span = T("本机全部账号   ·   ", "All accounts  ·  ") + MonthlyRange(m);
        var range = Tip(Txt(span, 12, Sub), span);
        range.TextWrapping = TextWrapping.Wrap;
        range.TextAlignment = TextAlignment.Right;
        range.TextTrimming = TextTrimming.None;
        var heading = Col("a *", title, Pad(End(range), 12));
        var cards = Col("* 12 * 12 *",
            Kpi(T("Token 总量", "Total tokens"), Num(m.Tokens), "token", Purple, Tint, Txt(T($"{N(m.Calls)} 次请求  ·  活跃 {m.Days} 天", $"{N(m.Calls)} calls · {m.Days} active {(m.Days == 1 ? "day" : "days")}"), 12, Sub),
                T("总量 ", "Total  ") + N(m.Tokens) + T(" Token\n扣除缓存 ", " tokens\nNet  ") + N(m.Tokens - m.Cached) + T(" Token", " tokens")),
            new Grid(), Kpi(T("输入缓存命中率", "Cache hit rate"), MonthlyHit(m), "pulse", Teal, Aqua, Txt(T("非缓存输入 ", "Uncached  ") + Num(m.Inputs - m.Cached), 12, Sub),
                T("缓存输入 ", "Cached input  ") + N(m.Cached) + T(" Token\n模型输出 ", " tokens\nOutput  ") + N(m.Outputs) + T(" Token", " tokens")),
            new Grid(), Kpi(T("API 等值", "Est. API cost"), MonthlyUSD(m), "wallet", Warm, Dark ? "#49312B" : "#FFF0DF",
                Txt(m.Unpriced > 0 ? T($"未定价 {N(m.Unpriced)} 笔", $"{N(m.Unpriced)} unpriced") : m.Calls > 0 ? T("约 ", "≈ ") + Cny(m.Cost) : T("尚无记录", "No data"), 12, Sub),
                T("本机请求的 API 估值，不代表订阅实际扣款。", "Estimated API cost of local requests. Actual charges may differ.")));
        var edit = ActionButton(fee > 0 ? T("修改支出", "Edit spend") : T("填写支出", "Add spend"), () => EditMonthlyFee(m.Month), "edit");
        var spend = Col("1.1* 1* 1* a",
            Stack(Txt(T("当月订阅支出", "Subscription"), 12, Sub), Pad(Txt(fee > 0 ? USD(fee) : T("未填写", "Not set"), 17, Ink, true), 0, 5)),
            Tip(Stack(Txt(T("等值 / 支出", "Value / spend"), 12, Sub), Pad(Txt(MonthlyRatio(m, fee), 17, Purple, true), 0, 5)),
                T("API 等值除以该月所有账号的订阅总支出。缺少价格或支出时暂停计算。", "Estimated API cost divided by all subscriptions this month. Requires pricing and monthly spend.")),
            Tip(Stack(Txt(T("周期平均已用", "Avg. quota used"), 12, Sub), Pad(Txt(MonthlyPeriodMean(m), 17, Teal, true), 0, 5)),
                T($"共 {m.Periods} 个周期，按每个周期在月内的最后一份额度快照取平均。", $"Average of the last quota readings in this month across {m.Periods} cycles.")), Mid(edit));

        var readings = monthView?.Readings(m.Month) ?? Array.Empty<Limit>();
        var groups = readings.GroupBy(q => MonthlyOwner(q, accounts))
            .OrderByDescending(g => g.Key == accountId && accountId > 0)
            .ThenByDescending(g => g.Max(q => q.Stamp)).ToList();
        var ledger = Stack(Col("* a", Txt(T("各账号额度快照", "Quota by account"), 15, Ink, true),
            Chip(T("每个周期月内末次快照", "Last reading per cycle"), Sub, Light)));
        if (groups.Count == 0)
            ledger.Children.Add(Pad(Empty(T("所选月份没有可用额度快照，其他用量统计不受影响。", "No quota readings for this month. Usage totals are still available.")), 0, 12));
        else
        {
            const string spec = "1.26* .7* 1.54* .82* 1.19*";
            ledger.Children.Add(HeadRow(Col(spec, Txt(T("本机账号", "Account"), 12, Sub), End(Txt(T("周期数", "Cycles"), 12, Sub)),
                End(Txt(T("平均已用", "Avg. used"), 12, Sub)), End(Tip(Txt(T("最高已用", "Highest"), 12, Sub), T("各周期月内末次已用比例的最大值", "Highest of the cycle closing percentages"))), End(Txt(T("末次快照", "Last seen"), 12, Sub)))));
            int i = 0;
            foreach (var g in groups)
            {
                if (i++ > 0)
                    ledger.Children.Add(Divider());
                string name = g.Key < 0 ? T("归属冲突", "Conflicting links") :
                    accounts.Find(g.Key)?.Name ?? T("待归属", "Unassigned");
                double avg = g.Average(x => x.Used);
                var used = Col("* 60", Bar(avg / 100, g.Key <= 0 ? Dim : Blue, 6), End(Txt($"{avg:0.#}%", 12.5, Ink, true)));
                var row = Col(spec, Tip(Txt(name, 13, g.Key < 0 ? Warm : g.Key == 0 ? Sub : Ink, true), name), End(Txt(N(g.Count()), 12.5)),
                    Pad(used, 24), End(Txt($"{g.Max(x => x.Used):0.#}%", 12.5)), End(Txt(MonthlyDate(m, g.Max(x => x.Stamp)), 12, Sub)));
                row.Height = 42;
                ledger.Children.Add(Pad(row, 6, 0, 6));
            }
        }
        var note = Txt(MonthlyBasis(m, tariff.UsdCny) + "\n" + T("每个周期仅取所选月份内最后一次用量快照，按现有账号关联分组。已用比例可能包含上月或其他设备的消耗。首次运行时历史数据可能不全。", "Each cycle uses its last reading in the selected month and its current account link. Readings can include earlier months or other devices. Local history may be incomplete."), 12, Sub);
        note.TextWrapping = TextWrapping.Wrap;
        note.LineHeight = Math.Max(20, note.FontSize * 1.55);
        var panel = Stack(heading, Pad(Rows("126", cards), 0, 14), Pad(PanelCard(spend, 16), 0, 16), Pad(PanelCard(ledger, 16), 0, 16), Pad(note, 3, 10, 3, 5));
        if (!string.IsNullOrWhiteSpace(MonthWarning))
        {
            var warning = Txt(MonthWarning, 12.5, Warm, true);
            warning.TextWrapping = TextWrapping.Wrap;
            panel.Children.Insert(0, Pad(warning, 2, 0, 2, 7));
        }
        return panel;
    }
}
