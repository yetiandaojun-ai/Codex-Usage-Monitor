using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace UsageDesk;

// Only the live implementation knows how to start Codex or locate its profile.
// The demo and preview have no filesystem journal, user settings or CLI fallback.
internal interface IUsageSource
{
    Journal OpenJournal();
    long LoginVersion();
    Task<(Limit Reading, string? Identity, List<Limit> Windows)> ReadQuota(CancellationToken stop, string salt);
    Dictionary<string, string> ReadTitles();
}

internal sealed class LocalUsageSource : IUsageSource
{
    public Journal OpenJournal() => new();
    public long LoginVersion()
    {
        try
        {
            return File.GetLastWriteTimeUtc(Path.Combine(Paths.Home, "auth.json")).Ticks;
        }
        catch (IOException) { return -1; }
        catch (UnauthorizedAccessException) { return -1; }
    }
    public Task<(Limit Reading, string? Identity, List<Limit> Windows)> ReadQuota(CancellationToken stop, string salt) =>
        Quota.FetchAccount(stop, salt);
    public Dictionary<string, string> ReadTitles() => LocalTitles.Read();
}

internal sealed class ExampleUsageSource : IUsageSource
{
    readonly SampleWorkspace data;
    internal bool LocalOnly
    {
        get; set;
    }
    // A preview can complete a synthetic response during a window rollover.
    internal Task<(Limit Reading, string? Identity, List<Limit> Windows)>? PendingRead
    {
        get; set;
    }
    public ExampleUsageSource(long now) => data = SampleWorkspace.Create(now);
    public Journal OpenJournal() => new(data);
    public long LoginVersion() => 0;
    public Task<(Limit Reading, string? Identity, List<Limit> Windows)> ReadQuota(CancellationToken stop, string salt)
    {
        stop.ThrowIfCancellationRequested();
        return PendingRead ?? Task.FromResult<(Limit, string?, List<Limit>)>((data.Active, "sample-01", new() { data.Active }));
    }
    public Dictionary<string, string> ReadTitles() => new(data.Titles);
    public void SeedOthers(AccountLedger accounts)
    {
        int id = 1;
        foreach (var item in data.Periods)
        {
            if (item.Window.Reset <= data.Active.Stamp || item.Window.Same(data.Active) || item.Window.Plan == "")
                continue;
            accounts.Observe("sample-" + (++id).ToString("00"), item.Window);
            if (id == 3)
                break;
        }
    }
}
