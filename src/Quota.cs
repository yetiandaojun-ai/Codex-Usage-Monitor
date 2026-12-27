using System;
using System.Text.Json;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

namespace UsageDesk;

static class Quota
{
    public static async Task<Limit> Fetch(CancellationToken shutdown) => (await FetchAccount(shutdown, null)).Reading;
    public static async Task<(Limit Reading, string? Identity)> FetchAccount(CancellationToken shutdown, string? salt)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        cts.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = cts.Token;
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
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--stdio");
        using var proc = Process.Start(start) ?? throw new IOException(T("无法连接 Codex", "Cannot connect to Codex"));
        proc.ErrorDataReceived += (_, _) => { };
        proc.BeginErrorReadLine();
        try
        {
            async Task<JsonElement> Call(string method, int id, object pars)
            {
                string msg = JsonSerializer.Serialize(new
                {
                    id,
                    method,
                    @params = pars
                });
                await proc.StandardInput.WriteLineAsync(msg.AsMemory(), ct);
                while (await proc.StandardOutput.ReadLineAsync(ct) is string line)
                {
                    if (!line.StartsWith('{'))
                        continue;
                    using var doc = JsonDocument.Parse(line);
                    var o = doc.RootElement;
                    if (o.Num("id", -1) != id || o.Str("method") != null)
                        continue;
                    if (o.At("error").ValueKind == JsonValueKind.Object)
                        throw new InvalidDataException(T("额度接口暂时不可用", "Quota service unavailable"));
                    return o.At("result").Clone();
                }
                throw new IOException(T("Codex 接口已断开", "Codex disconnected"));
            }
            await Call("initialize", 1, new
            {
                clientInfo = new
                {
                    name = "codex_usage_desk",
                    version = "3.2.1"
                },
                capabilities = new
                {
                    experimentalApi = true
                }
            });
            await proc.StandardInput.WriteLineAsync("{\"method\":\"initialized\",\"params\":{}}");
            async Task<string?> Identity(int id)
            {
                if (salt == null)
                    return null;
                try
                {
                    var result = await Call("account/read", id, new
                    {
                        refreshToken = false
                    });
                    return AccountLedger.Fingerprint(result.At("account").Str("email"), salt);
                }
                catch (InvalidDataException) { return null; }
            }
            var before = await Identity(3);
            var x = await Call("account/rateLimits/read", 2, new
            {
            });
            var limits = x.At("rateLimitsByLimitId").At("codex");
            if (limits.ValueKind != JsonValueKind.Object)
                limits = x.At("rateLimits");
            var n = x.At("rateLimitResetCredits").Num("availableCount", -1);
            var reading = Limit.Read(limits, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), true, n < 0 ? null : (int)n)
                ?? throw new InvalidDataException(T("未取得登录账号的额度", "Could not read quota for this account"));
            if (before != null && before != await Identity(4))
                throw new InvalidDataException(T("账号正在切换，稍后重试", "Account changed. Try again shortly."));
            return (reading, before);
        }
        finally
        {
            try
            {
                proc.StandardInput.Close();
                if (!proc.WaitForExit(1300))
                    proc.Kill();
            }
            catch { }
        }
    }
}
