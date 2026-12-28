using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace UsageDesk;

public partial class Dashboard
{
    // Scheduling uses elapsed seconds. Zero always means "due now".
    static long SyncClock => Environment.TickCount64 / 1000 + 1;
    long lastTickUtc, lastTickClock;

    void ResetAfterRollback(long now)
    {
        CancelQuota();
        nextLoginCheck = nextPoll = nextScan = lastCheck = lastNames = lastRequestFetch = 0;
        nextNotifyTry = noticeUntil = 0;
        forceScan = dailyDirty = true;
        lastUnmatchedStamp = noticeUntil = 0;
        anchorBook = null;
        historyStats.Clear();
        if (picked?.Stamp > now)
            picked = null;
        // Tick revalidates the login (including an unchanged file stamp) and
        // clears the prior account before polling. History mode must stay local.
        if (HistoryOnly)
        {
            live = latest = null;
            liveWindows.Clear();
            DataChanged();
            SyncCurrent(true);
            Render();
        }
    }

    CancellationTokenSource? quotaStop;
    readonly HashSet<Task> quotaWorkers = new();

    void CancelQuota()
    {
        var previous = quotaStop;
        quotaStop = null;
        getting = false;
        previous?.Cancel();
    }

    Task BeginShutdown()
    {
        closing = true;
        timer.Stop();
        // Cancellation can run pipe/process callbacks. Keep them off the UI
        // thread. Wait only for workers, never Poll or PublishMonths, whose
        // continuations need this dispatcher.
        var cancellation = shutdown.CancelAsync();
        return Task.WhenAll(quotaWorkers.Append(cancellation).Append(GetFinalMonthTask()));
    }

    static void WaitForShutdown(Task cleanup, int timeoutMs = 2000)
    {
        try
        {
            cleanup.Wait(timeoutMs);
        }
        catch (AggregateException) { /* A cancelled or failed worker has already finished. */ }
    }
}
