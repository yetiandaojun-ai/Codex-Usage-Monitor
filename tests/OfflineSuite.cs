using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Text.Json;
namespace UsageDesk;

internal static class OfflineSuite
{
    public static void Verify(string file)
    {
        var rates = Tariff.Embedded();
        void Check(bool ok, string msg)
        {
            if (!ok)
                throw new Exception(msg);
        }
        var temp = Path.Combine(Path.GetDirectoryName(file)!, "selftest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        CliTests.Run(temp);
        StateTests.Run();
        ChartTests.Run();
        AppearanceTests.Run();
        StartupTests.Run();
        ExchangeTests.Run();
        MaterialTests.Run();
        PriceTests.Run(temp);
        HistoryTests.Run(temp);
        AccountTests.Run(temp);
        ReportTests.Run(temp);
        JobTests.Run(temp);
        ProtocolTests.Run();
        SafetyTests.Run(temp);
        FloatTests.Run();
        SurgeTests.Run();
        MonthTests.Run();
        ForecastTests.Run(temp);
        var sessions = Path.Combine(temp, "sessions");
        Directory.CreateDirectory(sessions);
        using var tmp = new Journal(temp, Path.Combine(temp, "cache"));
        const long reset = 1800000000;
        long artificial = reset - 400000;
        var time = DateTimeOffset.FromUnixTimeSeconds(artificial);
        var met = new Limit(reset, 10080, 75, "pro", artificial);
        var path = Path.Combine(sessions, "test.jsonl");
        string Event(object o) => JsonSerializer.Serialize(new
        {
            timestamp = time,
            payload = o,
            type = "event_msg"
        }) + "\n";
        string Usage(string id, int n) => JsonSerializer.Serialize(new
        {
            timestamp = time,
            type = "token_usage_record",
            payload = new
            {
                model = "gpt-6.3-astra",
                response_id = id,
                usage = new
                {
                    input_tokens = n,
                    cached_input_tokens = 230000,
                    output_tokens = 900,
                    total_tokens = n + 900,
                    reasoning_output_tokens = 300
                }
            }
        }) + "\n";
        string Meter(long rs, string plan) => Event(new
        {
            type = "token_count",
            rate_limits = new
            {
                limit_id = "codex",
                plan_type = plan,
                primary = new
                {
                    used_percent = 75,
                    window_minutes = 10080,
                    resets_at = rs
                }
            }
        });
        string s = Usage("a", 272000);
        File.WriteAllText(path, s[..^3]);
        tmp.Scan(artificial);
        Check(tmp.Collect(met, artificial).Count == 0, "partial");
        File.AppendAllText(path, s[^3..] + Meter(reset, "pro") + s + Meter(reset, "pro") + Usage("foreign", 300000) + Meter(reset - 580, "prolite"));
        tmp.Scan(artificial);
        Check(tmp.Collect(met, artificial).Count == 1, "account / duplicate");
        File.AppendAllText(path, Event(new
        {
            type = "thread_settings_applied",
            thread_settings = new
            {
                service_tier = "priority"
            }
        }) + Usage("b", 272001) + Meter(reset + 1, "pro"));
        tmp.Scan(artificial);
        var rr = tmp.Collect(met, artificial);
        Check(rr.Count == 2, "append");
        if (rates.Models.ContainsKey("gpt-6.3-astra"))
        {
            var z = Totals.Sum(rr, rates, artificial, 0);
            Check(z.Output == 1800 && z.Reason == 600 && z.Calls == 2 && z.LongCount == 1 && z.Fast == 1 && z.Cache == 460000, "accounting");
        }
        File.WriteAllText(path, Usage("c", 272000) + Meter(reset, "pro"));
        tmp.Scan(artificial);
        Check(tmp.Collect(met, artificial).Count == 1, "truncate");
        using (var bytes = File.Create(path + ".zst"))
        using (var zip = new ZstdSharp.CompressionStream(bytes))
            zip.Write(Encoding.UTF8.GetBytes(Usage("d", 272000) + Meter(reset, "pro")));
        tmp.Scan(artificial);
        Check(tmp.Collect(met, artificial).Count == 2, "archive");
        Check(tmp.Collect(met with
        {
            Reset = reset + 86400
        }, artificial).Count == 0, "new window");
        var demo = SampleWorkspace.Create(artificial);
        using var simulated = new Journal(demo);
        Check(!Paths.LocalEnabled, "isolated verification");
        Check(simulated.Windows(artificial).Count == 11, "sample periods");
        var sampleTotals = Totals.Sum(simulated.Collect(demo.Active, artificial), rates, artificial, 0);
        Check(sampleTotals.Calls == 968 && sampleTotals.All == 207813716 && sampleTotals.Cache == 204111264, "synthetic totals");
        Check(simulated.Collect(demo.Active, artificial).Count > 100, "sample requests");
        Check(!simulated.ScanUpdates(artificial), "sample isolation");
        File.WriteAllText(file, JsonSerializer.Serialize(new
        {
            tests = "passed",
            mode = "offline",
            samplePeriods = demo.Periods.Count,
            sampleRows = demo.Periods.Sum(p => p.Rows.Count)
        }));
    }
}
