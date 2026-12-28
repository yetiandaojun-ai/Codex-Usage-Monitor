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
    internal static void Run(Tariff rates, string dir)
    {
        PendingBatches();
        FaultExpiry(dir);
        LargeEvents();
        Pricing(rates);
        Windows();
    }
    static void FaultExpiry(string dir)
    {
        var stale = Line("event_msg", new
        {
        }, -90 * 86400, false);
        var damaged = Line("event_msg", new
        {
            padding = new string('x', 530000),
            value = false
        }, -90 * 86400, false)
            .Replace("false", "xxx");
        var valid = Record("B", -1) + Meter(0, new
        {
            primary = Window(Reset, 10080, 10)
        });
        foreach (var marker in new[] { stale, damaged })
        {
            var seg = new Segment();
            Append(seg, Record("A", -2) + marker + valid);
            Check(seg.Invalid == 0 && seg.FirstFault == null && seg.Rows.Count == 2 &&
                seg.Rows[0].Meter == null && seg.Rows[1].Meter != null, "expired damage closes the batch without a coverage fault");
        }
        var undated = new Segment();
        Append(undated, "{\"type\":\"event_msg\",\"payload\":{\"timestamp\":\"2025-01-01T00:00:00Z\"}}\n");
        Check(undated.Invalid == 1 && undated.FirstFault == null, "a nested timestamp cannot date an unknown event");

        const int edge = -(int)Journal.HistorySeconds;
        var body = stale + Record("bad", edge + 4).Replace("\"total_tokens\":100000", "\"total_tokens\":1") +
            Line("event_msg", new
            {
            }, edge) + valid;
        foreach (bool packed in new[] { false, true })
        {
            string root = Path.Combine(dir, "expiry-" + Guid.NewGuid().ToString("N"));
            string folder = Directory.CreateDirectory(Path.Combine(root, packed ? "archived_sessions" : "sessions")).FullName;
            string cache = Path.Combine(root, "cache");
            if (packed)
            {
                using var stream = File.Create(Path.Combine(folder, "log.jsonl.zst"));
                using var zip = new ZstdSharp.CompressionStream(stream);
                zip.Write(Encoding.UTF8.GetBytes(body));
            }
            else
                File.WriteAllText(Path.Combine(folder, "log.jsonl"), body);
            using (var first = new Journal(root, cache))
            {
                first.Scan(Now);
                Check(first.Faults == 2, "the oldest included second is still covered");
            }
            using var warm = new Journal(root, cache);
            warm.ScanUpdates(Now);
            Check(warm.Faults == 2 && warm.ScanUpdates(Now + 1) && warm.Faults == 1 &&
                warm.ScanUpdates(Now + 5) && warm.Faults == 0 && warm.Capture(Now + 5).Rows.Count == 1,
                "dated faults expire in timestamp order after restart without a log append");
            warm.Scan(Now + 5);
            Check(warm.Faults == 0, "a deep replay agrees with incremental expiry");
        }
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
            "{\"type\":\"event_msg\",\"payload\":{\"rate_limits\":xxx,\"type\":\"token_count\"}}\n",
            "{\"type\":\"event_msg\",\"payload\":{\"rate_limits\":{},\"type\":false}}\n",
            "{\"type\":\"event_msg\",\"payload\":{\"rate_limits\":{},\"type\":\"\\u0020\"}}\n",
            "{\"type\":\"event_msg\",\"payload\":{\"x\":" + new string('[', 68) + new string(']', 68) + ",\"type\":\"token_count\"}}\n",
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
    static void LargeEvents()
    {
        const int cap = 512 * 1024;
        var text = string.Concat(Enumerable.Repeat("对话 \"token_count\" \\ ", 28000));
        var first = Record("A", -20);
        var last = Record("B", -4) + Meter(-3, new
        {
            plan_type = "plus",
            primary = Window(Reset, 10080, 9)
        });
        var meter = Meter(-18, new
        {
            plan_type = "pro",
            primary = Window(Reset, 10080, 5)
        })
            .Replace(Padding, new string('x', cap + 1));
        var unknown = Line("event_msg", new
        {
            text,
            type = "token_count",
            rate_limits = (object?)null
        });
        var broken = unknown.Replace("\"rate_limits\":null", "\"rate_limits\":xxx");
        var chat = Line("event_msg", new
        {
            text,
            type = "agent_message"
        });
        var array = Line("response_item", new
        {
            parts = Enumerable.Repeat(new
            {
                type = "token_count"
            }, 25000)
        });
        foreach (var boundary in new[] { meter, unknown, broken, chat, array })
        {
            var s = new Segment();
            Append(s, first + boundary + last);
            string? plan = boundary == meter ? "pro" : boundary == chat || boundary == array ? "plus" : null;
            Check(s.Rows.Count == 2 && s.Rows[0].Meter?.Plan == plan && s.Rows[1].Meter?.Plan == "plus" &&
                s.Invalid == (boundary == broken ? 1 : 0), "only a valid meter can assign pending requests across long records");
        }
        var verbose = Line("token_usage_record", new
        {
            text,
            model = Model,
            usage = Usage
        });
        var fromChunks = new Segment();
        Append(fromChunks, verbose);
        var direct = new Segment();
        direct.ReadLine(Encoding.UTF8.GetBytes(verbose.TrimEnd()), "sample", 0, Now - 3600);
        var edited = new Segment();
        Append(edited, verbose.Replace("token_count", "token_other"));
        Check(fromChunks.Rows.Single().Id == direct.Rows.Single().Id && direct.Rows[0].Id != edited.Rows.Single().Id,
            "anonymous IDs include omitted content and are independent of chunk boundaries");

        var raw = Encoding.UTF8.GetBytes(first + meter + last);
        var cut = Encoding.UTF8.GetByteCount(first + meter) - 80;
        using var file = new MemoryStream();
        var segment = new Segment();
        var chunk = new byte[12289];
        var line = new byte[cap];
        void Extend(int count)
        {
            int written = (int)file.Length;
            file.Position = written;
            file.Write(raw, written, count - written);
            file.Position = segment.ResumeOffset;
            segment.Append(file, "stream", Now - 3600, chunk, line);
        }
        Extend(cut);
        Check(segment.ResumeOffset == cut && segment.Pending == 0, "unfinished large record has no effect");
        segment = JsonSerializer.Deserialize<Segment>(JsonSerializer.Serialize(segment))!;
        Extend(cut + 5);
        Check(segment.Observed == cut + 5 && segment.Pending == 0, "warm append polls the new bytes");
        Extend(raw.Length);
        Check(segment.Offset == raw.Length && segment.Invalid == 0 && segment.Rows.Count == 2 &&
            segment.Rows[0].Meter?.Plan == "pro" && segment.Rows[1].Meter?.Plan == "plus", "replay completed record once");

        using var archive = new MemoryStream(Encoding.UTF8.GetBytes(first + meter.TrimEnd()));
        var packed = new Segment();
        packed.Append(archive, "archive", Now - 3600, chunk, line, sealedInput: true);
        Check(packed.Rows.Single().Meter?.Plan == "pro" && packed.Offset == archive.Length, "sealed large record without newline");

        var meta = new Segment();
        meta.Metadata("{\"type\":\"session_meta\",\"payload\":{\"id\":\"key\",\"cwd\":\"bad\\uD800\"}}"u8);
        Check(meta.SessionKey == Json.Hash("key") && meta.Project == "", "bad display label does not discard session identity");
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
        Check(badCounters.Rows.Count == 0 && badCounters.Invalid == 1 && badCounters.PricingWarnings == 0,
            "invalid counters remain coverage faults");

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
                Check(s.Invalid == 1 && s.PricingWarnings == 1 && totals.Calls == 1 && totals.All == 100000 &&
                    totals.Unpriced == 1 && totals.Cash == 0,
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
            var pair = s.Companions.Single();
            Check(pair.Primary == s.Last && pair.Secondary is { Minutes: 300, Used: 100, Stamp: Now },
                "both wire orders associate the exhausted short window with the accounting window");
            var fork = s.Fork();
            Append(fork, Meter(1, limits));
            var warm = JsonSerializer.Deserialize<Segment>(JsonSerializer.Serialize(fork))!;
            Check(s.Companions.Count == 1 && warm.Companions.Count == 2 && warm.Companions[0] == pair &&
                warm.Rows.Single().Meter == pair.Primary, "companions survive fork and cache without duplicating usage");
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
