using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UsageDesk;

internal static class ProtocolTests
{
    internal sealed class Channel : Quota.IChannel
    {
        public TextReader Output
        {
            get;
        }
        public TextWriter Input
        {
            get;
        }
        public bool Aborted
        {
            get; private set;
        }
        public bool Closed
        {
            get; private set;
        }
        internal Action? OnDispose
        {
            get; init;
        }

        public Channel(string script = "", TextReader? output = null, TextWriter? input = null)
        {
            Output = output ?? new StringReader(script);
            Input = input ?? new StringWriter();
        }

        public void Abort() => Aborted = true;
        public void Dispose()
        {
            OnDispose?.Invoke();
            Closed = true;
            Output.Dispose();
            Input.Dispose();
        }
    }

    // A redirected pipe may not react to a cancelled token.
    sealed class StalledReader : TextReader
    {
        readonly TaskCompletionSource<string?> eof = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => new(eof.Task);
        protected override void Dispose(bool disposing) => eof.TrySetResult(null);
    }

    sealed class StalledWriter : StringWriter
    {
        readonly TaskCompletionSource pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default) => pending.Task;
        protected override void Dispose(bool disposing) => pending.TrySetResult();
    }

    static void Check(bool ok, string message)
    {
        if (!ok)
            throw new Exception("Quota protocol: " + message);
    }

    static void Fails<T>(Task task, Channel channel, string message) where T : Exception
    {
        try
        {
            task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        }
        catch (T)
        {
            Check(channel.Aborted && channel.Closed, message + " cleanup");
            return;
        }
        throw new Exception("Expected " + message);
    }

    public static void Run()
    {
        const string a = "demo@example.invalid";
        const string salt = "test-only";
        const string init = "{\"id\":1,\"result\":{}}\n";
        const string error = "{\"id\":2,\"error\":{\"code\":-1}}\n";
        const string note = "banner\n{\"method\":\"limits/updated\"}\n{\"id\":2,\"method\":\"ping\"}\n{\"id\":99,\"error\":{}}\n";
        static string Reply(int id, object result) => JsonSerializer.Serialize(new
        {
            id,
            result
        }) + "\n";
        static string Identity(int id, string? email) => Reply(id, new
        {
            account = new
            {
                email
            }
        });
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var week = new
        {
            windowDurationMins = 10080,
            resetsAt = now + 72000,
            usedPercent = 20
        };
        var hours = new
        {
            windowDurationMins = 300,
            resetsAt = now + 1800,
            usedPercent = 100
        };
        var expired = week with
        {
            resetsAt = now
        };
        string Modern(object first, object second, long cards = 2) => Reply(2, new
        {
            rateLimitsByLimitId = new
            {
                codex = new
                {
                    limitId = "codex",
                    planType = "Pro",
                    primary = first,
                    secondary = second
                }
            },
            rateLimits = new
            {
                primary = week with
                {
                    usedPercent = 1
                }
            },
            rateLimitResetCredits = new
            {
                availableCount = cards
            }
        });

        var timeout = TimeSpan.FromSeconds(2);
        var script = init + Identity(3, a) + note + "  " + Modern(hours, week) + Identity(4, " DEMO@example.invalid ");
        var channel = new Channel(script);
        var pair = Quota.Run(channel, default, salt, timeout).GetAwaiter().GetResult();
        Check(channel.Closed && !channel.Aborted, "normal shutdown");
        Check(pair.Identity == AccountLedger.Fingerprint(a, salt) && pair.Identity != a, "normalized fingerprint");
        Check(pair.Reading is { Minutes: 10080, Used: 20, Plan: "pro", Cards: 2 } && pair.Windows.Count == 2 &&
            pair.Windows.Any(w => w.Minutes == 300 && w.Left == 0 && w.Reset == hours.resetsAt), "both windows");
        var sent = channel.Input.ToString()!.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
        Check(sent.Select(m => m.Str("method")).SequenceEqual(new[]
            { "initialize", "initialized", "account/read", "account/rateLimits/read", "account/read" }) &&
            sent.Select(m => m.Num("id", -1)).SequenceEqual(new long[] { 1, -1, 3, 2, 4 }) &&
            sent[0].At("params").At("capabilities").At("experimentalApi").ValueKind == JsonValueKind.True &&
            sent.Where(m => m.Str("method") == "account/read").All(m => m.At("params").At("refreshToken").ValueKind == JsonValueKind.False),
            "request order, ids and account flags");

        var reversed = Quota.Run(new Channel(init + Modern(week, hours, 0)), default, null, timeout).GetAwaiter().GetResult();
        Check(reversed.Windows.Count == 2 && reversed.Reading is { Minutes: 10080, Cards: 0 }, "reversed order and zero cards");
        var one = Quota.Run(new Channel(init + Modern(expired, hours, long.MaxValue)), default, null, timeout).GetAwaiter().GetResult();
        Check(one.Windows.Count == 1 && one.Reading is { Minutes: 300, Cards: null }, "expired window and invalid card count");
        var legacy = Reply(2, new
        {
            rateLimits = new
            {
                primary = week
            }
        });
        var old = Quota.Run(new Channel(init + legacy), default, null, timeout).GetAwaiter().GetResult();
        Check(old.Identity == null && old.Windows.Count == 1 && old.Reading.Cards == null, "old format without identity requests");
        var unknown = Quota.Run(new Channel(init + Identity(3, null) + legacy + Identity(4, " ")), default, salt, timeout).GetAwaiter().GetResult();
        Check(unknown.Identity == null && unknown.Reading.Used == 20, "anonymous reading");
        var missing = Quota.Run(new Channel(init + "{\"id\":3,\"error\":{}}\n" + legacy + "{\"id\":4,\"error\":{}}\n"),
            default, salt, timeout).GetAwaiter().GetResult();
        Check(missing.Identity == null, "account method unavailable");

        void Reject<T>(string script, string label, string? key = null) where T : Exception
        {
            var bad = new Channel(script);
            Fails<T>(Quota.Run(bad, default, key, timeout), bad, label);
        }
        Reject<QuotaIdentityChangedException>(init + Identity(3, a) + legacy + Identity(4, "other@example.invalid"), "switch", salt);
        Reject<QuotaIdentityChangedException>(init + Identity(3, null) + legacy + Identity(4, a), "login", salt);
        Reject<QuotaIdentityChangedException>(init + Identity(3, a) + legacy + Identity(4, null), "logout", salt);
        Reject<InvalidDataException>(init + Modern(expired, expired), "expired quota");
        Reject<InvalidDataException>(init + error, "RPC error");
        Reject<InvalidDataException>(init + Reply(2, new
        {
        }), "missing quota");
        Reject<IOException>(init + note, "closed pipe");
        Reject<JsonException>(init + "{invalid", "malformed JSON");

        using var stop = new CancellationTokenSource();
        var stalled = new Channel(output: new StalledReader());
        var pending = Quota.Run(stalled, stop.Token, salt, Timeout.InfiniteTimeSpan);
        stop.Cancel();
        Fails<OperationCanceledException>(pending, stalled, "cancel blocked read");
        var cancelled = new Channel();
        Fails<OperationCanceledException>(Quota.Run(cancelled, stop.Token, salt, timeout), cancelled, "already cancelled");
        Check(cancelled.Input.ToString() == "", "no write after cancellation");
        foreach (var blocked in new[] { new Channel(output: new StalledReader()), new Channel(input: new StalledWriter()) })
            Fails<OperationCanceledException>(Quota.Run(blocked, default, salt, TimeSpan.FromMilliseconds(40)), blocked, "pipe timeout");

        // A successful response may arrive while the child still ignores EOF.
        using var disposing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var exit = new CancellationTokenSource();
        var linger = new Channel(script)
        {
            OnDispose = () =>
            {
                disposing.Set();
                Check(release.Wait(5000), "release blocked cleanup");
            }
        };
        var cleanup = Task.Run(() => Quota.Run(linger, exit.Token, salt, Timeout.InfiniteTimeSpan));
        try
        {
            Check(disposing.Wait(4000), "reached cleanup");
            exit.Cancel();
            Check(linger.Aborted && !cleanup.IsCompleted, "abort remains registered until channel close");
        }
        finally { release.Set(); }
        cleanup.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        Check(linger.Closed, "cleanup after cancellation");
        Dashboard.CheckQuotaRuntime(init + Identity(3, a) + legacy + Identity(4, a));
    }
}
