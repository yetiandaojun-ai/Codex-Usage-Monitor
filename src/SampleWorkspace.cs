using System;
using System.Collections.Generic;
using System.Globalization;

namespace UsageDesk;

// All examples, including the session aliases, are synthetic. No host state,
// credentials, files, clock, network or global random seed are used here.
internal sealed class SampleWorkspace
{
    public Limit Active => Periods[0].Window;
    public List<(Limit Window, List<Entry> Rows)> Periods { get; } = new();
    public Dictionary<string, string> Titles { get; } = new(StringComparer.Ordinal);

    private const int Hour = 3600;
    private const int WeekMinutes = 7 * 24 * 60;
    private const int SessionCount = 32;
    private const int TailCount = 36;

    // Workloads vary across 36 buckets so the chart has both quiet and busy
    // intervals even if the same sample is opened in a different time zone.
    private static readonly int[] Activity =
    {
        14, 24, 36, 42, 28, 10, 5, 6, 19, 48, 60, 31,
        18, 13, 7, 4, 9, 22, 32, 43, 52, 27, 18, 14,
        7, 8, 22, 58, 73, 39, 34, 29, 16, 13, 21, 30
    };
    private static readonly string[] Projects =
    {
        "HarborUI", "OrbitPlanner", "CanopyKit", "RiverMap", "KiteLab", "QuartzNotes"
    };
    private static readonly string[] Topics =
    {
        "设计欢迎页", "完善筛选", "校验缓存", "检查布局",
        "整理图标", "导出摘要", "更新测试", "优化加载"
    };

    private SampleWorkspace()
    {
    }

    public static SampleWorkspace Create(long now)
    {
        var demo = new SampleWorkspace();
        // Only the first window represents the current simulated sign-in.
        // The second plan also has a request at 'now', even at local midnight.
        demo.AddPeriod("pro", now - 72L * Hour, now, 58);
        demo.AddPeriod("prolite", now - 55L * Hour, now, 37);
        demo.AddPeriod("pro", now - 146L * Hour, now - 2L * Hour, 84);
        demo.AddPeriod("pro", now - 240L * Hour, now - 73L * Hour, 96);
        demo.AddPeriod("prolite", now - 223L * Hour, now - 78L * Hour, 72);
        demo.AddPeriod("pro", now - 374L * Hour, now - 216L * Hour, 88);
        demo.AddPeriod("prolite", now - 391L * Hour, now - 236L * Hour, 95);
        demo.AddPeriod("pro", now - 408L * Hour, now - 242L * Hour, 91);
        demo.AddPeriod("", now - 499L * Hour, now - 357L * Hour, 42);
        demo.AddPeriod("prolite", now - 559L * Hour, now - 404L * Hour, 83);
        demo.AddPeriod("pro", now - 576L * Hour, now - 410L * Hour, 99);
        return demo;
    }

    private void AddPeriod(string plan, long start, long end, int used)
    {
        int period = Periods.Count;
        var window = new Limit(start + WeekMinutes * 60, WeekMinutes, used, plan, end,
            period == 0 ? 1 : null);
        var rows = new List<Entry>();
        var sessions = new string[SessionCount];
        for (int i = 0; i < sessions.Length; i++)
        {
            int ordinal = period * SessionCount + i;
            // The interface displays the first six characters. This odd
            // multiplier permutes the 24-bit suffix space without collisions.
            int alias = (ordinal * 0x531D3B + 0x12B7A1) & 0xFFFFFF;
            string key = alias.ToString("X6", CultureInfo.InvariantCulture) + "-DEMO";
            sessions[i] = key;
            Titles[key] = $"模拟 · {Projects[i % Projects.Length]} · {Topics[i % Topics.Length]}";
        }

        int count = 0;
        foreach (int value in Activity)
            count += value;
        long recent = end - 15 * 60;
        for (int bucket = 0; bucket < Activity.Length; bucket++)
        {
            int calls = Activity[(bucket + 5 * period) % Activity.Length];
            long a = start + (recent - start) * bucket / Activity.Length;
            long b = start + (recent - start) * (bucket + 1) / Activity.Length;
            for (int j = 0; j < calls; j++)
            {
                long instant = a + (b - a) * j / calls;
                int percentage = (used - 2) * rows.Count / count;
                Append(instant, percentage);
            }
        }
        // The latest 15 minutes have enough data to demonstrate a forecast
        // and both halves of the task-comparison view have requests.
        for (int j = 0; j < TailCount; j++)
        {
            long instant = recent + (end - recent) * j / (TailCount - 1);
            Append(instant, used - 2 + 2 * j / (TailCount - 1));
        }
        Periods.Add((window, rows));

        void Append(long time, int percentage)
        {
            int i = rows.Count;
            int n = i + period * 43;
            int slot = i < SessionCount ? i : (i % 10) switch
            {
                0 or 3 => 0,
                1 => 1,
                2 => 2,
                _ => (i * 13 + i / 10) % SessionCount
            };
            string model = (slot % 11) switch
            {
                1 or 5 => "gpt-6.2-astra",
                2 => "gpt-6.1-sol",
                6 => "gpt-6.1-terra",
                9 => "gpt-6-luna",
                _ => "gpt-6.3-astra"
            };
            string tier = (n % 13) switch
            {
                0 or 1 => "fast",
                _ => "standard"
            };
            string effort = (slot % 5) switch
            {
                0 => "xhigh",
                1 => "medium",
                4 => "low",
                _ => "high"
            };
            int input = 46_000 + (n * 12_791 + period * 5_123) % 338_000;
            int uncached = 540 + (n * 413) % 4_900;
            int output = 175 + (n * 181) % 1_340;
            int writes = n % 9 == 0 ? uncached / 3 : 0;
            string id = FormattableString.Invariant($"sample-{period:D2}-{i:D4}");
            var snapshot = window with
            {
                Stamp = time,
                Used = percentage,
                Cards = null
            };
            // Prices are deliberately absent. Both the live and sample paths
            // use the same tariff implementation and the same token identities.
            rows.Add(new Entry(id, time, model, tier, effort, input, input - uncached,
                writes, output, output / 3, snapshot, slot % 4 == 3)
            {
                SessionKey = sessions[slot],
                Project = Projects[slot % Projects.Length]
            });
        }
    }
}
