using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;

namespace UsageDesk;

public partial class Dashboard
{
    Button? syncBadge, refreshButton;
    bool HasReadIssue => fetchFailed || errors > 0;
    string HeaderAccountName => picked != null ? ViewAccountLabel() :
        CheckingIdentity ? T("账号列表", "Accounts") :
        HistoryOnly ? T("本机账号", "Accounts") : ViewAccountLabel();

    // Keep file errors independent of the connection mode. A successful
    // server poll does not establish that the local journal is complete.
    (string Text, bool Warning) FooterMessage()
    {
        if (prefs.SaveBlocked)
            return (T("设置只读，请重新打开以恢复", "Settings read-only. Reopen to recover."), true);
        if (fetchFailed)
            return (ready ? T("读取失败，显示上次统计 · 正在重试", "Read failed · Retrying with saved data") :
                T("读取失败，正在重试", "Read failed · Retrying"), true);
        if (book != null && book.MissingRoots != 0)
            return (T("日志目录不可用 · 暂停明细导出", "Log folder unavailable · Export paused"), true);
        if (errors > 0)
            return (T($"{N(errors)} 处读取异常 · 统计可能不完整", $"{N(errors)} log errors · Data may be incomplete"), true);
        if (accounts.SaveFailed)
            return (T("账号账本未保存 · 请重新同步", "Ledger not saved · Retry sync"), true);
        if (archive.Failed && !archive.Loaded)
            return (T("额度轨迹不可读 · 解除占用后重启", "History unavailable · Unlock and reopen"), true);
        if (CheckingIdentity)
            return (T("身份待确认 · 暂停分享和导出", "Unverified · Sharing paused"), true);
        if (accountOverlap && picked == null && page < 3)
            return (T("周期归属冲突，未计入用量", "Cycle conflict. Usage excluded."), true);
        if (manualRefresh)
            return (HistoryOnly ? T("正在重新扫描本机记录…", "Rescanning local activity…") :
                T("正在核对本机记录与额度…", "Checking activity and quota…"), false);
        if (offline && !HistoryOnly)
            return (T("同步失败 · 点击查看详情", "Sync failed · View details"), true);
        if (ratesBad)
            return (T("使用备用价格表 · 查看详情", "Fallback rates · View details"), true);
        if (alertError != null)
            return (alertError, true);
        if (stats.Unpriced > 0)
            return (T($"{N(stats.Unpriced)} 笔未定价", $"{N(stats.Unpriced)} unpriced"), true);
        if (book != null && book.CounterConflicts > 0)
            return (T($"{N(book.CounterConflicts)} 笔用量冲突，未计入", $"{N(book.CounterConflicts)} conflicting totals excluded"), true);
        if (book != null && book.PricingWarnings > 0)
            return (T("存在计价字段异常 · 查看详情", "Pricing warnings · View details"), true);
        if (unknown > 0)
            return (T($"{N(unknown)} 笔待确认", $"{N(unknown)} pending"), false);
        if (HistoryOnly)
            return (T("仅本地记录，未查询账号", "Local history only"), false);
        if (refreshPending)
            return (T("额度窗口已到期，等待更新", "Window expired · Refresh pending"), false);
        return (IsSample ? T("模拟数据", "Sample data") : !ready ? T("准备中…", "Loading…") :
            Active() == null ? T("等待额度同步", "Waiting for quota") : T("用量已同步", "Synced"), false);
    }

    (string Text, string Color, string Fill) ConnectionBadge(Limit? q)
    {
        string warning = Dark ? "#482F20" : "#FFF1E1";
        if (HasReadIssue)
            return (T("读取异常", "Log error"), Warm, warning);
        if (CheckingIdentity)
            return (T("身份待确认", "Unverified"), Warm, warning);
        if (manualRefresh || getting && !HistoryOnly || refreshPending && !offline)
            return (HistoryOnly ? T("扫描中…", "Scanning…") : T("同步中…", "Syncing…"), Purple, Tint);
        if (HistoryOnly)
            return (T("仅本机历史", "Local only"), Sub, Light);
        if (offline)
            return (q == null ? T("未连接", "Offline") : T("上次快照", "Snapshot"), Warm, warning);
        if (IsSample)
            return (T("演示模式", "Demo"), Teal, Aqua);
        if (q == null)
            return (syncComplete ? T("额度未同步", "No quota") : T("连接中…", "Connecting…"), Warm, warning);
        return (T("已连接", "Connected"), Teal, Aqua);
    }

    Border? actionBar;
    TextBlock? actionText;

    // This live region carries transient confirmations and rejections. A
    // persistent read/sync error remains visible in the status bar below it.
    Border ActionFeedback()
    {
        actionText = Txt("", 12.5, Ink, true);
        actionText.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(actionText, AutomationLiveSetting.Polite);
        var close = Tool("close", T("关闭操作提示", "Dismiss notification"), () =>
        {
            noticeUntil = 0;
            UpdateActionFeedback();
        });
        actionBar = Pad(Box(Col("a * a", Pad(Icon("info", Purple, 16), 9, 0, 11),
            Pad(actionText, 0, 6, 9, 6), close), Tint, 9, 3), 21, 6, 21, 0);
        actionBar.Visibility = Visibility.Collapsed;
        return actionBar;
    }
    void UpdateActionFeedback()
    {
        if (actionBar == null || actionText == null)
            return;
        if (string.IsNullOrWhiteSpace(notice) || noticeUntil <= Now)
        {
            actionBar.Visibility = Visibility.Collapsed;
            return;
        }
        if (actionBar.Visibility == Visibility.Visible && actionText.Text == notice)
            return;
        actionText.Text = notice;
        actionBar.Visibility = Visibility.Visible;
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(actionText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    void RenderSyncStatus(Limit? q)
    {
        UpdateActionFeedback();
        if (netStatus != null)
        {
            var badge = ConnectionBadge(q);
            netStatus.Text = badge.Text;
            netStatus.Foreground = B(badge.Color);
            if (syncBadge != null)
                syncBadge.Background = B(badge.Fill);
            if (syncDot != null)
                syncDot.Fill = B(badge.Color);
        }
        if (refreshButton != null)
        {
            refreshButton.IsEnabled = !manualRefresh;
            refreshButton.ToolTip = manualRefresh ? T("正在更新，请稍候…", "Updating…") : RefreshText;
        }
        if (footer != null)
        {
            string scan = T("本机 ", "Local ") + Clock(lastCheck);
            footer.Text = HistoryOnly ? scan + T("  ·  仅本机历史", "  ·  Local only") :
                IsSample ? T("演示模式  ·  未连接本机账号", "Demo  ·  No local account connected") :
                !ready ? T("本机统计准备中", "Preparing local usage") :
                CheckingIdentity || q == null ? scan : scan + T("    额度 ", "    Quota ") + Clock(live?.Stamp ?? 0) +
                (fallback ? T("（上次同步）", " (cached)") : "");
            footer.ToolTip = footer.Text;
        }
        if (statusMsg != null)
        {
            var message = FooterMessage();
            statusMsg.Text = message.Text;
            statusMsg.ToolTip = message.Text;
            statusMsg.Foreground = B(message.Warning ? Warm : manualRefresh ? Purple : Sub);
        }
    }
    FrameworkElement IdentityPanel()
    {
        var title = T("账号身份待确认", "Waiting for sign-in verification");
        var note = loginUnverified
            ? T("登录状态已变化。确认新账号前，已隐藏上次余额并暂停分享和导出。", "The sign-in changed. The previous balance is hidden and sharing is paused until verification.")
            : T("已收到额度读数，但无法确认所属账号。账号用量、分享和导出已暂停。", "We received quota data without a verified account. Account usage and sharing are paused.");
        if (accounts.SaveFailed)
            note = T("账号信息未能保存，已暂停账号统计。请检查文件占用或写入权限后重新同步。", "Account information could not be saved. Check file access, then retry.");
        else if (archive.Failed && !archive.Loaded)
            note = T("无法读取历史轨迹，暂时不能安全分配新账号编号。请检查文件占用，恢复后重新打开助手。", "Could not read previous quota history. New account assignment is paused. Restore file access and reopen the monitor.");
        var retry = ActionButton(T("重新同步", "Retry"), Manual, "refresh", true);
        var heading = Row(Box(Icon("people", Purple, 19), Tint, 9, 9), Pad(Txt(title, 17, Ink, true), 10));
        var panel = Pad(PanelCard(Stack(heading, Pad(AccountNote(note), 0, 13, 0, 17),
            Row(retry, Pad(ActionButton(T("查看历史记录", "View history"), ReturnHistory, "clock"), 10))), 24), 0, 16);
        panel.VerticalAlignment = VerticalAlignment.Top;
        return panel;
    }
}
