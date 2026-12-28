using System;
using System.Linq;
using System.Collections.Generic;

namespace UsageDesk;

public partial class Dashboard
{
    Journal? anchorBook;
    long anchorRevision = -1, anchorTime;
    Limit[] anchorReadings = Array.Empty<Limit>();
    LimitPair[] pairedReadings = Array.Empty<LimitPair>();
    long lastUnmatchedStamp;

    void BindObservedAnchors(long now)
    {
        if (book == null)
            return;
        var revision = book.Revision;
        if (!ReferenceEquals(anchorBook, book) || anchorRevision != revision || now < anchorTime)
        {
            // Keep distinct original resets. Folding R+20 into R must not hide
            // that the same request is also within 30 seconds of R+40.
            // Cache by immutable journal revision, not by the one-second UI timer.
            anchorReadings = book.Readings(now).Concat(book.Windows(now))
                .GroupBy(q => (q.Plan, q.Minutes, q.Reset))
                .Select(g => g.MaxBy(q => q.Stamp)!).ToArray();
            pairedReadings = book.Companions(now).GroupBy(p => (p.Primary.Plan, p.Primary.Minutes, p.Primary.Reset,
                p.Secondary.Minutes, p.Secondary.Reset)).Select(g => g.Last())
                .OrderByDescending(p => p.Primary.Stamp).ThenByDescending(p => p.Secondary.Used).ToArray();
            anchorRevision = revision;
            anchorBook = book;
        }
        anchorTime = now;
        accounts.BindWindows(anchorReadings, accountId <= 0 ? live : null, now);
    }
    void UpdatePairedLimit(Limit main, long now)
    {
        if (pairedReadings.Length == 0 || main.Reset <= now || main.Stamp > now || main.Plan.Length == 0 ||
            accountId <= 0 || !accounts.Matches(main).Any(l => l.Owner == accountId && l.Automatic))
            return;
        foreach (var pair in pairedReadings)
        {
            var primary = pair.Primary;
            var other = pair.Secondary;
            if (primary.Stamp <= main.Stamp)
                break;
            if (primary.Stamp > now || other.Reset <= now || primary.Reset <= now ||
                primary.Stamp != other.Stamp || !AccountLedger.Same(primary, main))
                continue;
            // A journal can refine an already identified pair, not create a
            // cross-account association for a new reset or an unknown cycle.
            int i = liveWindows.FindIndex(q => q.Minutes != main.Minutes && AccountLedger.Same(other, q) && q.Reset > now);
            if (i < 0 || accounts.Conflict(primary) || accounts.Conflict(other))
            {
                if (primary.Stamp > lastUnmatchedStamp && !getting)
                {
                    lastUnmatchedStamp = primary.Stamp;
                    nextPoll = 0;
                }
                return;
            }
            var cap = liveWindows[i];
            if (other.Stamp < cap.Stamp || other.Stamp == cap.Stamp && !accounts.SaveFailed || other.Stamp >= cap.Reset || other.Stamp < cap.Start - 30)
                return;
            var refreshed = cap with
            {
                Used = other.Used,
                Stamp = other.Stamp
            };
            liveWindows[i] = refreshed;
            accounts.RememberLimits(accountId, main, new() { refreshed });
            return;
        }
    }
}
