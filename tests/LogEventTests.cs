using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace UsageDesk;

internal static class LogEventTests
{
    const long Now = 1800000000, Reset = Now + 86400;
    const string Model = "gpt-6.3-astra";
    static readonly string Padding = new('x', 350);
    static readonly object Usage = new { input_tokens = 100000, output_tokens = 0, total_tokens = 100000 };

    static void Check(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException("Log event: " + message);
    }
    static string Line(string type, object payload, int delta = 0, bool reversed = true)
    {
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(Now + delta);
        return (reversed ? JsonSerializer.Serialize(new
        {
            padding = Padding,
            payload,
            type,
            timestamp
        }) :
            JsonSerializer.Serialize(new
            {
                timestamp,
                type,
                payload
            })) + "\n";
    }
    static string Record(string id, int delta = 0) => Line("token_usage_record",
        new
        {
            response_id = id,
            model = Model,
            usage = Usage
        }, delta);
    static string Meter(int delta, object? limits) => Line("event_msg",
        new
        {
            padding = Padding,
            rate_limits = limits,
            type = "token_count"
        }, delta);
    static object Window(long reset, int minutes, int used) =>
        new
        {
            resets_at = reset,
            window_minutes = minutes,
            used_percent = used
        };
    static void Append(Segment segment, string lines)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(lines));
        segment.Append(input, "sample", Now - 3600, new byte[71], new byte[4096]);
    }
    internal static void Run(Tariff rates)
    {
        PendingBatches();
        Pricing(rates);
        Windows();
    }
    static void PendingBatches()
    {
        var first = Meter(-95, new
        {
            primary = Window(Reset, 10080, 10)
        }) + Record("A", -90);
        var second = Record("B", -20) + Meter(-19, new
        {
            primary = Window(Reset + 1040, 10080, 15)
        }) +
            Meter(-2, new
            {
                primary = Window(Reset + 1040, 10080, 67)
            });
        void Verify(Segment s)
        {
            Check(s.Rows.Count == 2 && s.Rows[0].Meter == null && s.Rows[1].Meter is { Used: 15, Reset: Reset + 1040 },
                "a later snapshot belongs only to B");
            Check(s.Pending == 2 && s.Last?.Used == 67 && s.Readings.Select(x => x.Used).SequenceEqual(new double[] { 10, 15, 67 }),
                "a later observation updates history without rebinding the request");
        }
        foreach (var boundary in new[]
        {
            Meter(-89, null), Line("event_msg", new { type = "token_count" }, -89),
            Meter(-89, new { primary = Window(Reset, 10080, 101) }),
            Meter(-89, new { primary = Window(Now - 89, 10080, 5) }),
            Meter(-89, new { limit_id = "other", primary = Window(Reset, 10080, 20) }),
            Line("event_msg", new { type = "token_count" }, -89, false)[..^3] + "\n",
            Line("event_msg", new { type = "token_count" }).Replace("\"timestamp\"", "\"missing\"")
        })
        {
            var full = new Segment();
            Append(full, first + boundary + second);
            Verify(full);
            var split = new Segment();
            Append(split, first);
            Append(split, boundary[..^5]);
            Check(split.Pending == 0 && split.Observed > split.Offset, "an unfinished line has no effect before its newline");
            // The reader resumes from the last committed newline.
            Append(split, boundary);
            Check(split.Pending == 1 && split.Rows.Single().Meter == null, "the boundary commits even without a usable meter");
            var fork = split.Fork();
            Append(fork, second);
            Verify(fork);
            Check(split.Rows.Count == 1 && split.Readings.Count == 1, "fork owns both lists");
            var warm = JsonSerializer.Deserialize<Segment>(JsonSerializer.Serialize(split))!;
            Append(warm, second);
            Verify(warm);
        }
    }
    static void Pricing(Tariff rates)
    {
        var payload = new
        {
            response_id = "same",
            usage = Usage,
            model = Model,
            service_tier = "fast"
        };
        foreach (var line in new[]
        {
            Line("token_usage_record", payload, reversed: false),
            Line("token_usage_record", payload),
            Line("token_usage_record", payload).Replace("token_usage_record", @"token_usage_\u0072ecord")
        })
        {
            var s = new Segment();
            Append(s, line);
            Check(s.Invalid == 0 && s.Rows.Single().Id == Json.Hash("same") && rates.Estimate(s.Rows[0])?.USD == 1.60m,
                "reordered and escaped type fields preserve Fast pricing");
        }

        var context = Line("turn_context", new
        {
            model = Model,
            service_tier = "fast"
        });
        var inherited = Line("token_usage_record", new
        {
            usage = Usage
        });
        var setup = new Segment();
        Append(setup, Line("session_meta", new
        {
            id = "test",
            source = new
            {
                subagent = new
                {
                }
            }
        }) +
            context + Line("event_msg", new
            {
                thread_settings = new
                {
                    reasoning_effort = "high"
                },
                type = "thread_settings_applied"
            }) +
            inherited + Line("token_usage_record", new
            {
                model = (string?)null,
                service_tier = (string?)null,
                usage = Usage
            }));
        Check(setup.Invalid == 0 && setup.Rows.Count == 2 && setup.Rows.All(x => x.Agent && x.SessionKey == Json.Hash("test") &&
            x.Effort == "high" && rates.Estimate(x)?.USD == 1.60m), "old clients can omit or leave overrides null");

        var optional = new Segment();
        Append(optional, Record("default") + context + Line("token_usage_record", new
        {
            service_tier = "unlisted",
            usage = Usage
        }) + inherited);
        Check(optional.Invalid == 0 && optional.Rows.Count == 3 && rates.Estimate(optional.Rows[0])?.USD == 0.80m &&
            optional.Rows[1].Tier == "unlisted" && rates.Estimate(optional.Rows[1]) == null && rates.Estimate(optional.Rows[2])?.USD == 1.60m,
            "omitted, unknown and inherited tiers remain distinct");
        var badCounters = new Segment();
        Append(badCounters, Record("bad").Replace("\"total_tokens\":100000", "\"total_tokens\":1"));
        Check(badCounters.Rows.Count == 0 && badCounters.Invalid == 1, "reordered events still validate counters");

        foreach (var bad in new object[] { new { name = "fast" }, 2, false, "  " })
        {
            foreach (var lines in new[]
            {
                Line("token_usage_record", new { model = Model, service_tier = bad, usage = Usage }),
                context + Line("token_usage_record", new { service_tier = bad, usage = Usage }),
                context + Line("token_usage_record", new { model = bad, usage = Usage }),
                context + Line("turn_context", new { model = bad }) + inherited,
                context + Line("event_msg", new { thread_settings = new { service_tier = bad }, type = "thread_settings_applied" }) + inherited
            })
            {
                var s = new Segment();
                Append(s, lines);
                var totals = Totals.Sum(s.Rows, rates, Now, 0);
                Check(s.Invalid == 1 && totals.Calls == 1 && totals.All == 100000 && totals.Unpriced == 1 && totals.Cash == 0,
                    "malformed pricing overrides retain tokens without inheriting a price");
            }
        }
        var irrelevant = new Segment();
        Append(irrelevant, Record("before") + Line("response_item", new
        {
            type = "token_count"
        }) +
            Line("event_msg", new
            {
                type = "agent_message",
                text = "token_usage_record"
            }) +
            Meter(0, new
            {
                primary = Window(Reset, 10080, 15)
            }));
        Check(irrelevant.Invalid == 0 && irrelevant.Rows.Single().Meter?.Used == 15, "ignore unrelated nested event names");
    }
    static void Windows()
    {
        var week = Window(Reset, 10080, 20);
        var shortWindow = Window(Now + 900, 300, 100);
        foreach (var limits in new[] { new { primary = week, secondary = shortWindow }, new { primary = shortWindow, secondary = week } })
        {
            var data = JsonSerializer.SerializeToElement(limits);
            Check(Limit.ReadWindows(data, Now).Count == 2 && Limit.Read(data, Now)?.Minutes == 10080, "prefer the valid weekly window");
            var s = new Segment();
            Append(s, Record("one") + Meter(0, limits));
            Check(s.Readings.Single().Minutes == 10080 && s.Rows.Single().Meter == s.Last, "one log observation per event");
        }
        var live = JsonSerializer.SerializeToElement(new
        {
            limitId = "codex",
            planType = "Pro",
            primary = new
            {
                resetsAt = Now - 1,
                windowDurationMins = 10080,
                usedPercent = 20
            },
            secondary = new
            {
                resetsAt = Now + 60,
                windowDurationMins = 300,
                usedPercent = 100
            }
        });
        Check(Limit.Read(live, Now, true, 2) is { Minutes: 300, Used: 100, Plan: "pro", Cards: 2 } &&
            Limit.ReadWindows(live, Now, true).Count == 1, "expired weekly window cannot hide the active five-hour window");
    }
}
