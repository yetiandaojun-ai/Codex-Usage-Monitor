using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace UsageDesk;

// The auth file timestamp may be unchanged when the service reports a
// different identity during the two reads. Do not treat this as an outage.
sealed class QuotaIdentityChangedException() : IOException(T("账号正在切换，稍后重试", "Account changed. Try again shortly."));

static class Quota
{
    public static async Task<Limit> Fetch(CancellationToken shutdown) =>
        (await FetchAccount(shutdown, null)).Reading;

    public static Task<(Limit Reading, string? Identity, List<Limit> Windows)> FetchAccount(
        CancellationToken shutdown, string? salt)
    {
        shutdown.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Paths.Cli())
        {
            WorkingDirectory = Paths.Local,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        start.Environment["CODEX_HOME"] = Paths.Home;
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--stdio");
        shutdown.ThrowIfCancellationRequested();
        return Run(new AppServer(start), shutdown, salt, TimeSpan.FromSeconds(25));
    }

    internal interface IChannel : IDisposable
    {
        TextReader Output
        {
            get;
        }
        TextWriter Input
        {
            get;
        }
        void Abort();
    }

    // Only the child we just started can be stopped by this channel.
    sealed class AppServer : IChannel
    {
        readonly Process child;
        int aborted;
        public TextReader Output => child.StandardOutput;
        public TextWriter Input => child.StandardInput;

        public AppServer(ProcessStartInfo start)
        {
            child = Process.Start(start) ?? throw new IOException(T("无法连接 Codex", "Cannot connect to Codex"));
            try
            {
                child.ErrorDataReceived += (_, _) => { };
                child.BeginErrorReadLine();
            }
            catch
            {
                Abort();
                Dispose();
                throw;
            }
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref aborted, 1) != 0)
                return;
            try
            {
                child.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException)
            {
                // Tree enumeration can fail even when we can still terminate our own child.
                try
                {
                    child.Kill();
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
            }
        }

        public void Dispose()
        {
            using (child)
            {
                try
                {
                    if (Volatile.Read(ref aborted) == 0)
                    {
                        // All writes are already flushed. A broken stdin must not
                        // prevent termination of a child that ignores EOF.
                        try
                        {
                            child.StandardInput.BaseStream.Dispose();
                            if (child.WaitForExit(1300))
                                return;
                        }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
                        Abort();
                    }
                    if (!child.WaitForExit(1300))
                        throw new IOException(T("无法停止额度查询进程", "Could not stop the quota process"));
                }
                finally
                {
                    child.StandardInput.BaseStream.Dispose();
                    child.StandardOutput.Dispose();
                }
            }
        }
    }

    internal static async Task<(Limit Reading, string? Identity, List<Limit> Windows)> Run(
        IChannel channel, CancellationToken shutdown, string? salt, TimeSpan timeout)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        cts.CancelAfter(timeout);
        var ct = cts.Token;
        // Redirected Windows pipes can ignore cancellation while a read is in
        // progress. Keep the abort registration alive through Dispose as well:
        // the child may still be waiting for input after its last reply.
        using var registration = ct.Register(channel.Abort);
        using var owned = channel;
        try
        {
            var response = await Exchange(channel, salt, ct).WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return response;
        }
        catch
        {
            channel.Abort();
            ct.ThrowIfCancellationRequested();
            throw;
        }
    }

    static async Task<(Limit Reading, string? Identity, List<Limit> Windows)> Exchange(
        IChannel channel, string? salt, CancellationToken ct)
    {
        async Task Send(object message)
        {
            ct.ThrowIfCancellationRequested();
            var json = JsonSerializer.Serialize(message);
            ct.ThrowIfCancellationRequested();
            await channel.Input.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
            await channel.Input.FlushAsync(ct).ConfigureAwait(false);
        }

        async Task<JsonElement> Call(string method, int id, object pars)
        {
            await Send(new
            {
                id,
                method,
                @params = pars
            }).ConfigureAwait(false);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var line = await channel.Output.ReadLineAsync(ct).ConfigureAwait(false)
                    ?? throw new IOException(T("Codex 接口已断开", "Codex disconnected"));
                ct.ThrowIfCancellationRequested();
                if (!line.TrimStart().StartsWith('{'))
                    continue;
                using var doc = JsonDocument.Parse(line);
                var o = doc.RootElement;
                if (o.Num("id", -1) != id || o.TryGetProperty("method", out _))
                    continue;
                if (o.At("error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
                    o.At("result").ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException(T("额度接口暂时不可用", "Quota service unavailable"));
                return o.At("result").Clone();
            }
        }

        async Task<string?> Identity(int id)
        {
            if (salt == null)
                return null;
            try
            {
                var result = await Call("account/read", id, new
                {
                    refreshToken = false
                }).ConfigureAwait(false);
                return AccountLedger.Fingerprint(result.At("account").Str("email"), salt);
            }
            catch (InvalidDataException) { return null; }
        }

        await Call("initialize", 1, new
        {
            clientInfo = new
            {
                name = "codex_usage_desk",
                version = "3.4.0"
            },
            capabilities = new
            {
                experimentalApi = true
            }
        }).ConfigureAwait(false);
        await Send(new
        {
            method = "initialized",
            @params = new
            {
            }
        }).ConfigureAwait(false);
        var before = await Identity(3).ConfigureAwait(false);
        var x = await Call("account/rateLimits/read", 2, new
        {
        }).ConfigureAwait(false);
        var limits = x.At("rateLimitsByLimitId").At("codex");
        if (limits.ValueKind != JsonValueKind.Object)
            limits = x.At("rateLimits");
        var n = x.At("rateLimitResetCredits").Num("availableCount", -1);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var windows = Limit.ReadWindows(limits, now, true, n is >= 0 and <= int.MaxValue ? (int)n : null);
        if (windows.Count == 0)
            throw new InvalidDataException(T("未取得登录账号的额度", "Could not read quota for this account"));
        if (before != await Identity(4).ConfigureAwait(false))
            throw new QuotaIdentityChangedException();
        long confirmed = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        windows.RemoveAll(q => q.Reset <= confirmed);
        var reading = Limit.Preferred(windows)
            ?? throw new InvalidDataException(T("额度窗口已过期", "The quota window has expired"));
        return (reading, before, windows);
    }
}
