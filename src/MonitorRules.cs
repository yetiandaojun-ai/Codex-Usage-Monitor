using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
namespace UsageDesk;

internal sealed record AlertMark(string Kind, string Plan, long Reset, int Minutes, string Date, decimal Threshold, int Account = 0)
{
    public bool Same(AlertMark other)
    {
        if (Kind != other.Kind || Date != other.Date || Threshold != other.Threshold)
            return false;
        if (Account > 0 && other.Account > 0)
        {
            if (Account != other.Account)
                return false;
            if (Kind == "cost")
                return true;
        }
        return Plan == other.Plan && Minutes == other.Minutes && Math.Abs(Reset - other.Reset) <= 30;
    }
}
internal static class MonitorRules
{
    internal static string WindowLabel(Limit q) => WindowLabel(q.Minutes);
    internal static string WindowLabel(int minutes) => minutes switch
    {
        10080 => T("周额度", "Weekly"),
        _ when minutes % 60 == 0 => T($"{minutes / 60} 小时额度", $"{minutes / 60}-hour"),
        _ => T($"{minutes} 分钟额度", $"{minutes}-min")
    };
    internal static List<Limit> Windows(Limit? main, IEnumerable<Limit> additional, long now)
    {
        var result = new List<Limit>(2);
        if (main == null || main.Stamp > now)
            return result;
        if (main.Reset > now)
            result.Add(main);
        foreach (var q in additional)
        {
            if (q.Plan != main.Plan || q.Reset <= now || q.Minutes <= 0 || q.Used is < 0 or > 100 ||
                !double.IsFinite(q.Used) || q.Stamp > now || q.Stamp < q.Start - 30 || result.Any(x => x.Same(q)))
                continue;
            result.Add(q);
        }
        return result;
    }
    // A snapshot without the account API is never assumed to belong to the logged-in user.
    internal static Limit? Resolve(Limit? server, Limit? log, long now)
    {
        if (server == null || server.Reset <= now || server.Stamp > now)
            return null;
        if (log != null && AccountLedger.Same(server, log) && log.Stamp > server.Stamp && log.Stamp <= now && log.Plan != "" && log.Reset > now)
            return log with
            {
                Cards = server.Cards,
                Plan = server.Plan,
                Reset = server.Reset
            };
        return server;
    }
    internal static IEnumerable<AlertMark> Due(Preferences p, Limit q, decimal cost, DateTime day, int account = 0)
    {
        if (p.LowLimit > 0 && q.Left <= p.LowLimit)
            yield return new("quota", q.Plan, q.Reset, q.Minutes, "", p.LowLimit, account);
        if (p.DailyBudget > 0 && cost >= p.DailyBudget)
            yield return new("cost", q.Plan, q.Reset, q.Minutes, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), p.DailyBudget, account);
    }
    internal static bool Seen(Preferences prefs, AlertMark k) => prefs.Alerts.Any(item => item.Same(k));
    internal static IEnumerable<(Limit Window, AlertMark Mark)> Pending(Preferences p, List<Limit> windows, decimal cost, DateTime day, int account)
    {
        for (int i = 0; i < windows.Count; i++)
            foreach (var mark in Due(p, windows[i], i == 0 ? cost : 0, day, account))
                if (!Seen(p, mark))
                    yield return (windows[i], mark);
    }
    internal static Rect Fit(Rect rect, Rect area)
    {
        double width = Math.Min(rect.Width, area.Width), height = Math.Min(rect.Height, area.Height);
        return new Rect(Math.Clamp(rect.X, area.Left, Math.Max(area.Left, area.Right - width)),
                        Math.Clamp(rect.Y, area.Top, Math.Max(area.Top, area.Bottom - height)), width, height);
    }
}
public partial class Dashboard
{
    List<Limit> liveWindows = new();
    List<Limit> ActiveLimits() => MonitorRules.Windows(Active(), liveWindows, Now);
    long nextNotifyTry;
    bool syncComplete, forceScan;

    long pendingVolume;
    bool fallback => live == null || live.Reset <= Now || live.Stamp > Now || offline;
    bool disconnected => picked == null && Active() == null;
    bool waitingLive => !syncComplete && getting;
    string pendingText => unknown == 0 ? T("没有待确认的请求", "No pending requests") : T($"{N(unknown)} 笔 · {Num(pendingVolume)} Token 暂未计入", $"{N(unknown)} pending · {Num(pendingVolume)} tokens excluded");
    string rateNotice => tariff.Warning ?? (ratesBad ? T("无法更新价格表，正在使用上一份价格。", "Using the previous rate card.") : "");
    string? alertError;
    void CheckWarnings()
    {
        var q = Active();
        if (IsSample || q == null || accountId <= 0 || accountOverlap || refreshPending || HasReadIssue || fallback || tray == null || Now < nextNotifyTry || !ready)
            return;
        var currentDay = prefs.DailyBudget > 0 ? ConfirmedToday() : null;
        var today = currentDay?.Cash ?? 0;
        var pending = MonitorRules.Pending(prefs, ActiveLimits(), today, DateTime.Today, accountId).ToList();
        if (pending.Count == 0)
            return;
        var messages = pending.Select(a => a.Mark.Kind == "quota" ? MonitorRules.WindowLabel(a.Window) +
            T($"剩余 {a.Window.Left:0.#}%，下次重置 {DateLabel(a.Window.Reset)}。", $" · {a.Window.Left:0.#}% left. Resets {DateLabel(a.Window.Reset)}.") :
            T($"今日 API 等值 {Cash(currentDay!)}，仅供参考。", $"Today’s estimated API cost is {Cash(currentDay!)}."));
        try
        {
            tray.ShowBalloonTip(7000, "Codex · " + ActiveAccountLabel() + " · " + q.Title + T(" 用量提醒", " usage alert"), string.Join("\n", messages), Forms.ToolTipIcon.Info);
            prefs.Alerts.RemoveAll(x => x.Reset < Now - 86400 * 31);
            prefs.Alerts.AddRange(pending.Select(x => x.Mark));
            alertError = null;
            Save();
        }
        catch (Exception) { alertError = T("系统通知暂不可用", "System notifications unavailable"); nextNotifyTry = Now + 300; }
    }
    void MoveInsideWorkArea(double x, double y, double width, double height, bool compact)
    {
        if (preview != null)
            return;
        var dpi = VisualTreeHelper.GetDpi(this);
        Rect area = SystemParameters.WorkArea;
        bool saved = double.IsFinite(x) && double.IsFinite(y) && !(x == -1 && y == -1);
        if (saved)
        {
            var center = new System.Drawing.Point((int)((x + width / 2) * dpi.DpiScaleX), (int)((y + height / 2) * dpi.DpiScaleY));
            var screen = Forms.Screen.FromPoint(center).WorkingArea;
            area = new Rect(screen.Left / dpi.DpiScaleX, screen.Top / dpi.DpiScaleY, screen.Width / dpi.DpiScaleX, screen.Height / dpi.DpiScaleY);
        }
        else
        {
            x = compact ? area.Right - width - 22 : area.Left + (area.Width - width) / 2;
            y = compact ? area.Bottom - height - 22 : area.Top + (area.Height - height) / 2;
        }
        if (!compact)
            UseNormalMinimum(area);
        var rect = MonitorRules.Fit(new Rect(x, y, Math.Max(MinWidth, width), Math.Max(MinHeight, height)), area);
        Width = rect.Width;
        Height = rect.Height;
        Left = rect.X;
        Top = rect.Y;
    }
    void DisplayChanged(object? s, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            AdjustForDisplay();
        });
    }
    internal static string TrayCaption(string value)
    {
        if (value.Length <= 127)
            return value;
        int edge = 0;
        foreach (int i in StringInfo.ParseCombiningCharacters(value))
        {
            if (i > 126)
                break;
            edge = i;
        }
        return value[..edge] + "…";
    }
    void RefreshTray()
    {
        var q = Active();
        if (tray == null)
            return;
        string state = fallback ? T(" · 快照", " · Cached") : "";
        if (CheckingIdentity)
        {
            tray.Text = T("Codex · 正在核实登录账号", "Codex · Verifying sign-in");
            return;
        }
        if (q == null)
        {
            tray.Text = HistoryOnly ? T("Codex · 仅本机历史", "Codex · Local history only") : T("Codex · 等待额度同步", "Codex · Waiting for quota");
            return;
        }
        string details = string.Join(" · ", ActiveLimits().OrderBy(x => x.Left).Select(x => MonitorRules.WindowLabel(x) +
            (x.Left <= 0 ? T($" 限用至 {DateLabel(x.Reset)}", $" blocked until {DateLabel(x.Reset)}") :
                T($" 剩余 {x.Left:0.#}%", $" {x.Left:0.#}% left"))));
        string total = refreshPending ? PendingForecast.Title : accountOverlap ? T("周期归属冲突", "Cycle conflict") :
            T($"本轮 {Num(currentSum.All)} Token   {Cash(currentSum)}", $"Cycle {Num(currentSum.All)} tokens   {Cash(currentSum)}");
        tray.Text = TrayCaption($"Codex{state} · {details}\n{ActiveAccountLabel()} · {q.Title} · {total}");
    }
    List<Entry> currentRows = new();
    Totals currentSum = new();
    Limit? currentForRows;
    void SyncCurrent(bool refresh)
    {
        var q = Active();
        if (refresh || (currentForRows != null || q != null) && (currentForRows?.Same(q) != true || currentForRows?.Reset != q?.Reset))
        {
            currentRows = q != null && ready && !AwaitingPrimary && !accountOverlap ? book.Collect(q, Now) : new();
            currentSum = Totals.Sum(currentRows, tariff, Now, 0);
            currentForRows = q;
        }
        RefreshTray();
    }
}
