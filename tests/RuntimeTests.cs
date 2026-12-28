using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace UsageDesk;

public partial class Dashboard
{
    // Run dispatcher continuations explicitly so a retired poll can finish
    // after its replacement starts. Never open a profile, window or process.
    sealed class PollContext : SynchronizationContext
    {
        readonly BlockingCollection<Action> queued = new();
        public override void Post(SendOrPostCallback d, object? state) => queued.Add(() => d(state));
        internal void Until(Func<bool> done)
        {
            while (!done())
            {
                if (!queued.TryTake(out var action, 4000))
                    throw new TimeoutException("Missing poll continuation");
                action();
            }
        }
    }

    sealed class PausedReply(string script, int stage) : StringReader(script)
    {
        readonly TaskCompletionSource<string?> reply = new();
        readonly TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int line;
        string? response;
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            response = ReadLine();
            if (++line != stage)
                return new(response);
            waiting.SetResult();
            return new(reply.Task);
        }
        internal bool Paused => waiting.Task.Wait(4000);
        internal void Release() => reply.SetResult(response);
    }

    sealed class PollFixture : IUsageSource
    {
        internal ProtocolTests.Channel Channel = null!;
        internal CancellationToken Stop;
        internal int LoginReads;
        public long LoginVersion()
        {
            LoginReads++;
            return 0;
        }
        public Journal OpenJournal() => new(SampleWorkspace.Create(Now));
        public Dictionary<string, string> ReadTitles() => new();
        public Task<(Limit Reading, string? Identity, List<Limit> Windows)> ReadQuota(CancellationToken stop, string salt)
        {
            Stop = stop;
            return Quota.Run(Channel, stop, salt, TimeSpan.FromSeconds(15));
        }
    }

    Dashboard(PollFixture fixture)
    {
        source = fixture;
        prefs = new Preferences { LocalAccess = true, HistoryOnly = false, FxSource = FxRates.Card };
        archive = MeterArchive.Open(null);
        accounts = AccountLedger.Load(null);
        book = fixture.OpenJournal();
        tariff = Tariff.Embedded();
        mini = true;
    }

    internal static void CheckQuotaRuntime(string script)
    {
        StateTests.Check(!Paths.LocalEnabled, "isolated quota runtime");
        var fixture = new PollFixture();
        var d = new Dashboard(fixture);
        var previous = SynchronizationContext.Current;
        var queue = new PollContext();
        string selected = CliLocator.Selected;
        try
        {
            SynchronizationContext.SetSynchronizationContext(queue);
            for (int stage = 1; stage <= 4; stage++)
                foreach (bool history in new[] { false, true })
                {
                    d.prefs.Approve("test", CliLocator.Selected = "synthetic");
                    d.ResetConnectionState();
                    var gate = new PausedReply(script, stage);
                    var old = fixture.Channel = new ProtocolTests.Channel(output: gate);
                    var poll = d.Poll();
                    StateTests.Check(gate.Paused, "reach quota phase " + stage);
                    var oldStop = fixture.Stop;
                    string before = old.Input.ToString()!;
                    d.prefs.Approve("test", CliLocator.Selected = history ? "" : "replacement");
                    d.ResetConnectionState();
                    StateTests.Check(oldStop.IsCancellationRequested && old.Aborted && !d.getting, "retire quota phase " + stage);
                    var next = new PausedReply(script, 1);
                    fixture.Channel = new ProtocolTests.Channel(output: next);
                    var replacement = d.Poll();
                    if (!history)
                        StateTests.Check(next.Paused && fixture.Stop != oldStop, "independent connection");
                    gate.Release();
                    queue.Until(() => poll.IsCompleted);
                    poll.GetAwaiter().GetResult();
                    StateTests.Check(old.Closed && before == old.Input.ToString() && d.live == null &&
                        d.getting == !history && replacement.IsCompleted == history, "no commands or state leaks after switch " + stage);
                    if (history)
                        continue;
                    d.InvalidateLogin(1);
                    StateTests.Check(fixture.Stop.IsCancellationRequested && fixture.Channel.Aborted, "sign-in change aborts query");
                    next.Release();
                    queue.Until(() => replacement.IsCompleted);
                    replacement.GetAwaiter().GetResult();
                }

            var future = new Limit(Now + 7200, 300, 55, "pro", Now + 3600);
            var current = future with
            {
                Stamp = Now,
                Used = 10
            };
            StateTests.Check(MonitorRules.Resolve(current, future, Now) == current &&
                MonitorRules.Resolve(future, null, Now) == null && MonitorRules.Windows(future, new[] { future }, Now).Count == 0,
                "never present a future server or journal reading");
            d.prefs.Approve("test", CliLocator.Selected = "synthetic");
            d.ResetConnectionState();
            d.refreshPending = d.manualRefresh = true;
            fixture.Channel = new ProtocolTests.Channel();
            var failed = d.Poll();
            queue.Until(() => failed.IsCompleted);
            failed.GetAwaiter().GetResult();
            StateTests.Check(d.offline && d.refreshPending && !d.manualRefresh && d.nextPoll > SyncClock,
                "failed refresh keeps the expired constraint pending without locking manual retry");
            d.lastTickUtc = Now - 7200;
            d.nextLoginCheck = d.nextPoll = d.nextScan = SyncClock + 120;
            int reads = fixture.LoginReads;
            d.Tick();
            StateTests.Check(!d.reading && !d.getting && fixture.LoginReads == reads,
                "a UTC jump does not advance the polling interval");

            // Leave the pre-rollback worker in Dispose until after shutdown.
            using var cleaning = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var retired = fixture.Channel = new ProtocolTests.Channel(script)
            {
                OnDispose = () =>
                {
                    cleaning.Set();
                    StateTests.Check(release.Wait(8000), "release retired quota worker");
                }
            };
            var retiredPoll = d.Poll();
            StateTests.Check(cleaning.Wait(4000), "old channel waiting for EOF");
            d.live = d.latest = future;
            d.liveWindows.Add(future);
            d.lastCheck = future.Stamp;
            d.reading = true; // A running scan must be followed by a full scan.
            var paused = new PausedReply(script, 1);
            fixture.Channel = new ProtocolTests.Channel(output: paused);
            d.Tick();
            StateTests.Check(paused.Paused && fixture.LoginReads > reads && d.forceScan && d.nextScan == 0 &&
                d.lastCheck == 0 && d.Active() == null && d.liveWindows.Count == 0 && d.CheckingIdentity && d.fallback,
                "clock rollback forces immediate login, quota and scan checks");
            var drain = d.BeginShutdown();
            WaitForShutdown(drain, 30);
            StateTests.Check(retired.Aborted && !retired.Closed && !drain.IsCompleted,
                "bounded shutdown includes retired workers");
            release.Set();
            WaitForShutdown(drain);
            StateTests.Check(drain.IsCompleted && fixture.Stop.IsCancellationRequested && fixture.Channel.Aborted &&
                fixture.Channel.Closed, "shutdown drains the channel without pumping the dispatcher");
            paused.Release();
            queue.Until(() => d.quotaWorkers.Count == 0);
            retiredPoll.GetAwaiter().GetResult();
        }
        finally
        {
            d.CancelQuota();
            d.book.Dispose();
            CliLocator.Selected = selected;
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }
}
