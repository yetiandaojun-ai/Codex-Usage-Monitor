using System;
using System.Linq;
using System.Text.Json;
namespace UsageDesk;

public partial class Dashboard
{
    // Identity, selected filters and immutable data observed by the person
    // opening a save dialog. A WPF modal dialog still pumps the UI dispatcher.
    sealed record ExportTicket(int Page, int SignedIn, int? Selected, long Epoch, long Login,
        string Generation, string Filter, Tariff Prices, Entry[] Rows, Journal Book, long Revision,
        bool LocalOnly, MonthStore.View? Month);
    ExportTicket? displayedReportTicket;
    long reportRevision => displayedReportTicket?.Revision ?? -1;
    long measuredExportRevision = -1;
    bool TimedExport => page < 3 && MeasuringHere;
    string ExportScope() => page == 8 ? JsonSerializer.Serialize(new
    {
        reportMode,
        reportProject,
        reportPeriod,
        reportDimension,
        reportSort,
        reportAscending,
        English,
        month = reportMode == 2 && displayedReportMonth is { } m ? new
        {
            selectedReportMonth,
            m.Month,
            spend = MonthlySpendFor(m.Month),
            MonthWarning
        } : null
    }) : JsonSerializer.Serialize(new
    {
        period,
        inspect,
        query,
        filter,
        focusName,
        backPage,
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
        task = TimedExport ? CurrentMeasurement?.Id : null
    });
    long AuthStamp() => HistoryOnly || IsSample ? 0 : source.LoginVersion();
    bool SafeToShare => ready && book != null && book.MissingRoots == 0 && !(AwaitingPrimary && page < 3 && picked == null) && !CheckingIdentity && !fetchFailed && accounts.IsAvailable && !accounts.SaveFailed &&
        (HistoryOnly || IsSample || loginChanged == 0 && loginVersion >= 0) &&
        (page >= 3 || !ViewConflict && viewing != null) && JobExportReady;
    ExportTicket CaptureExport(Entry[] rows, long revision, MonthStore.View? month = null) =>
        new(page, accountId, accountFocus, connectionEpoch, HistoryOnly || IsSample ? 0 : loginVersion,
            accounts.Generation, ExportScope(), tariff, rows, book, revision, HistoryOnly, month);
    ExportTicket? PrepareExport(bool aggregate = false)
    {
        if (closing || book == null || !SafeToShare ||
            (aggregate ? page != 8 || displayedReportTicket == null : exportList.Count == 0) ||
            (TimedExport && measuredExportRevision != book.Revision) ||
            (page == 6 && accountFocus == null) || (!HistoryOnly && !IsSample && loginVersion != AuthStamp()))
        {
            Notify(T("暂无可核验的记录，或账号与计量状态已变化。请刷新后重试。", "No verified records or the account changed. Refresh and try again."));
            return null;
        }
        // An aggregate has no request list to recheck. Never re-stamp it with
        // the latest revision when a scan has already replaced the source rows.
        return aggregate ? displayedReportTicket :
            CaptureExport(exportList.ToArray(), TimedExport ? measuredExportRevision : book.Revision);
    }
    ExportTicket? PrepareReportExport() => PrepareExport(true) is { } ticket && ConfirmExport(ticket) ? ticket : null;

    // Many rows have the same pair of anchors. Only reuse the link decision,
    // never the request's assignment. A correction must invalidate that exact row.
    readonly record struct OwnerCheck(AccountLedger Ledger, long Revision, int? Owner, string Plan,
        int Minutes, long Reset, string AssignedPlan, long AssignedReset);
    OwnerCheck? verifiedOwner;
    bool VerifiedRowOwner(Entry row, int? owner) => VerifiedRowOwner(row, owner, book.CanonicalFor(row));
    bool VerifiedRowOwner(Entry row, int? owner, Limit? assigned)
    {
        if (row.Meter is not { } raw || assigned == null || !raw.Same(assigned))
            return false;
        var check = new OwnerCheck(accounts, accounts.Revision, owner, raw.Plan, raw.Minutes, raw.Reset, assigned.Plan, assigned.Reset);
        if (verifiedOwner == check)
            return true;
        if (accounts.Conflict(raw) || accounts.Conflict(assigned))
            return false;
        if (raw.Plan.Length == 0 && assigned.Plan.Length != 0)
        {
            // The journal found exactly one named period. A second account may
            // still have a compatible reading that only exists in the ledger.
            foreach (var link in accounts.Links)
                if (raw.Same(link.Snapshot) && !string.Equals(link.Snapshot.Plan, assigned.Plan, StringComparison.OrdinalIgnoreCase) &&
                    (accounts.Conflict(link.Snapshot) || accounts.Matches(link.Snapshot).Count != 0))
                    return false;
            raw = raw with
            {
                Plan = assigned.Plan
            };
            if (accounts.Conflict(raw))
                return false;
        }
        if (owner.HasValue && (!accounts.Matches(assigned).Any(l => l.Owner == owner) ||
            accounts.Matches(raw).Any(l => l.Owner != owner)))
            return false;
        verifiedOwner = check;
        return true;
    }
    bool ExportStillValid(ExportTicket ticket)
    {
        if (closing || book == null || book != ticket.Book || HistoryOnly != ticket.LocalOnly ||
            page != ticket.Page || accountId != ticket.SignedIn || accountFocus != ticket.Selected ||
            connectionEpoch != ticket.Epoch || ticket.Generation != accounts.Generation || ticket.Login != AuthStamp() ||
            (!HistoryOnly && !IsSample && ticket.Login != loginVersion) ||
            ExportScope() != ticket.Filter || !ReferenceEquals(ticket.Prices, tariff) || !SafeToShare)
            return false;
        long revision = book.Revision;
        var now = Now;
        RebindWindows(now);
        if (!SafeToShare)
            return false;
        if (page == 8)
        {
            if (ticket.Revision != revision || ticket.Revision != reportRevision ||
                (reportMode == 2 && (ticket.Month == null || !ReferenceEquals(ticket.Month, monthView))))
                return false;
        }
        else
        {
            if (TimedExport && (ticket.Revision != revision || measuredExportRevision != revision))
                return false;
            // An ordinary export can survive appends. Verify each original row
            // against both the displayed filter and its current journal period.
            var allowed = exportList.ToHashSet();
            int? owner = page == 6 ? accountFocus : page < 3 && picked == null ? accountId : null;
            foreach (var row in ticket.Rows)
            {
                var assigned = book.CanonicalFor(row);
                if (!allowed.Contains(row) || row.Time < now - Journal.HistorySeconds || row.Time > now ||
                    !VerifiedRowOwner(row, owner, assigned) ||
                    (page == 5 && (dayPlan == null || dayPlan.Length != 0 && assigned?.Plan != dayPlan)))
                    return false;
            }
        }
        return ticket.Login == AuthStamp() && ticket.Epoch == connectionEpoch && book.Revision == revision;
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
