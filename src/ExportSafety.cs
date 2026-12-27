using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
namespace UsageDesk;

public partial class Dashboard
{
    // Identity, selected filters and immutable data observed by the person
    // opening a save dialog. A WPF modal dialog still pumps the UI dispatcher.
    sealed record ExportTicket(int Page, int SignedIn, int? Selected, long Epoch, long Login,
        string Generation, string Filter, Tariff Prices, Entry[] Rows, long Revision);
    string ExportScope() => System.Text.Json.JsonSerializer.Serialize(new
    {
        period,
        inspect,
        query,
        filter,
        focusName,
        zoomStart,
        zoomEnd,
        cycle = picked == null ? null : new
        {
            picked.Plan,
            picked.Reset,
            picked.Minutes
        },
        daySelected,
        days,
        dayPlan,
        accountScope,
        reportMode,
        reportProject,
        reportPeriod,
        reportDimension,
        task = MeasuringHere ? CurrentMeasurement?.Id : null
    });
    long AuthStamp() => HistoryOnly || IsSample ? 0 : source.LoginVersion();
    bool SafeToShare => ready && !CheckingIdentity && !fetchFailed && accounts.IsAvailable && !accounts.SaveFailed &&
        (page >= 3 || !ViewConflict && viewing != null) && JobExportReady;
    ExportTicket? PrepareExport(bool aggregate = false)
    {
        if (!SafeToShare || (!aggregate && exportList.Count == 0) ||
            (page == 6 && accountFocus == null) || (!HistoryOnly && !IsSample && (loginChanged != 0 || loginVersion != AuthStamp())))
        {
            Notify(T("暂无可核验的记录，或账号与计量状态已变化。请刷新后重试。", "No verified records or the account changed. Refresh and try again."));
            return null;
        }
        return new(page, accountId, accountFocus, connectionEpoch, AuthStamp(), accounts.Generation,
            ExportScope(), tariff, aggregate ? Array.Empty<Entry>() : exportList.ToArray(), book.Revision);
    }
    bool ExportStillValid(ExportTicket ticket)
    {
        if (closing || book == null || page != ticket.Page || accountId != ticket.SignedIn || accountFocus != ticket.Selected ||
            connectionEpoch != ticket.Epoch || ticket.Generation != accounts.Generation || ticket.Login != AuthStamp() ||
            ExportScope() != ticket.Filter || !ReferenceEquals(ticket.Prices, tariff) || !SafeToShare)
            return false;
        var now = Now;
        RebindWindows(now);
        if (!SafeToShare)
            return false;
        if (ticket.Rows.Length == 0)
            return ticket.Revision == book.Revision;
        var allowed = exportList.ToHashSet();
        if (ticket.Rows.Any(row => !allowed.Contains(row)))
            return false;
        // Appends are safe when every request in the original export is unchanged.
        // Also check the authoritative journal if a scan published while the dialog was open.
        var snapshot = book.Capture(now);
        var present = snapshot.Rows.ToHashSet();
        if (ticket.Rows.Any(row => !present.Contains(row)))
            return false;
        foreach (var m in ticket.Rows.Select(x => x.Meter).OfType<Limit>().DistinctBy(q => (q.Plan, q.Minutes, q.Reset)))
        {
            var q = book.Canonical(m) ?? m;
            if (accounts.Conflict(q))
                return false;
            int? owner = page == 6 ? accountFocus : page < 3 && picked == null ? accountId : null;
            if (owner.HasValue && !accounts.Matches(q).Any(link => link.Owner == owner))
                return false;
        }
        return book.Revision == snapshot.Revision && ticket.Login == AuthStamp() && ticket.Epoch == connectionEpoch;
    }
    bool ConfirmExport(ExportTicket ticket)
    {
        if (ExportStillValid(ticket))
            return true;
        Notify(T("账号、范围或记录已变化，已取消写入。请重新核对后导出。", "Account, selection or data changed. No file written. Review and export again."));
        return false;
    }
    string ExportTarget()
    {
        if (page == 6 && accountFocus is int id)
            return accounts.Find(id)?.Name ?? T("未确认账号", "Unverified account");
        if (page == 5)
            return DailyCaption;
        return ViewAccountLabel();
    }
}
