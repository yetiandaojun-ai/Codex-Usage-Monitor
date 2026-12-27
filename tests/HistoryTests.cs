using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace UsageDesk;

/// <summary>Offline checks for rollover, grouping and cache privacy. Uses only a dedicated test folder.</summary>
internal static class HistoryTests
{
    internal static void Run(string dir)
    {
        var root = Path.Combine(dir, "history-" + Guid.NewGuid().ToString("N"));
        var sessions = Path.Combine(root, "sessions");
        var archive = Path.Combine(root, "archived_sessions");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(sessions);
        Directory.CreateDirectory(archive);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long next = now + 240000;
        var current = new Limit(next, 10080, 42, "pro", now);
        var previous = new Limit(now + 4700, 10080, 85, "pro", now - 350);
        var oldest = new Limit(now - 28 * 86400, 10080, 70, "pro", now - 28 * 86400 - 3600);
        var outside = new Limit(now - 31 * 86400, 10080, 77, "pro", now - 31 * 86400 - 3600);
        var near = current with
        {
            Reset = next - 600
        };
        var other = current with
        {
            Plan = "prolite"
        };
        const string thread = "test-thread-445566", folder = "Project-XX443322";
        static void Check(bool ok, string msg)
        {
            if (!ok)
                throw new InvalidDataException("History: " + msg);
        }
        string Line(string type, long time, object payload) =>
            JsonSerializer.Serialize(new
            {
                timestamp = DateTimeOffset.FromUnixTimeSeconds(time),
                type,
                payload
            }) + "\n";
        string Meta() => Line("session_meta", now - 800, new
        {
            id = thread,
            cwd = @"C:\Dir\" + folder,
            source = "vscode"
        });
        string Record(long time, string id) => Line("token_usage_record", time, new
        {
            thread_id = thread,
            response_id = id,
            model = "gpt-6.3-astra",
            usage = new
            {
                input_tokens = 566,
                cached_input_tokens = 520,
                output_tokens = 20,
                total_tokens = 586
            }
        });
        string Meter(long time, Limit q) => Line("event_msg", time, new
        {
            type = "token_count",
            rate_limits = new
            {
                limit_id = "codex",
                plan_type = q.Plan,
                primary = new
                {
                    used_percent = q.Used,
                    window_minutes = q.Minutes,
                    resets_at = q.Reset
                }
            }
        });
        string Add(long time, string id, Limit q) => Record(time, id) + Meter(time, q);
        string raw = Path.Combine(sessions, "raw.jsonl");
        string z = Path.Combine(archive, "two.jsonl.zst");
        File.WriteAllText(raw, Meta() + Add(outside.Stamp, "x", outside) + Add(oldest.Stamp, "oldest", oldest)
            + Add(now - 610, "older", previous) + Add(now - 120, "other-time", near)
            + Add(now - 100, "one", current) + Add(now - 90, "other-plan", other)
            + Add(now - 80, "two", current with
            {
                Reset = next + 12
            }) + Add(now - 45, "ambiguous", current with
            {
                Plan = ""
            }));
        using (var dest = File.Create(z))
        using (var zip = new ZstdSharp.CompressionStream(dest))
            zip.Write(Encoding.UTF8.GetBytes(Meta() + Add(now - 100, "one", current) + Add(now - 20, "three", current)));
        void Baseline(Journal j)
        {
            j.ScanUpdates(now);
            var wins = j.Windows(now);
            Check(j.Faults == 0 && wins.Count == 5, "scope");
            Check(wins[0].Reset == next && wins[0].Plan == "pro", "latest");
            Check(wins.SequenceEqual(wins.OrderByDescending(x => x.Stamp)), "order");
            Check(j.Windows(now, current with
            {
                Reset = next + 991
            }).Count == 6, "include live even without logs");
            var rows = j.Collect(current, now);
            Check(rows.Count == 3 && j.Uncertain == 1, "dedup / plan isolation / unknown");
            Check(rows.All(e => e.SessionKey == Json.Hash(thread) && e.Project == folder), "cross-file grouping");
            Check(j.Collect(other, now).Count == 1 && j.Collect(near, now).Count == 1, "separate account");
            Check(j.Collect(previous, now).Count == 1 && j.Collect(oldest, now).Count == 1, "history");
            Check(j.Collect(outside, now).Count == 0, "expiry");
        }
        using (var initial = new Journal(root, cache))
            Baseline(initial);
        foreach (var path in Directory.EnumerateFiles(cache, "*.json"))
        {
            var content = File.ReadAllText(path);
            Check(!content.Contains(thread) && !content.Contains(folder), "no raw identifiers");
        }
        using var book = new Journal(root, cache);
        Baseline(book);
        File.AppendAllText(raw, Record(now - 4, "pending"));
        book.Scan(now);
        Check(book.Collect(current, now).Count == 3 && book.Uncertain == 2, "unattributed");
        File.AppendAllText(raw, Meter(now - 3, current));
        book.Scan(now);
        Check(book.Collect(current, now).Count == 4, "late marker");
        File.Move(raw, Path.Combine(archive, "raw.jsonl"));
        book.Scan(now);
        Check(book.Collect(current, now).Count == 4, "moved archive");
        Check(book.Windows(now + 32 * 86400).Count == 0 && book.Collect(current, now + 32 * 86400).Count == 0, "rolling cutoff");
        var jitter = new StringBuilder(Meta());
        for (int i = 0; i < 40; i++)
        {
            long at = now - 3900 + i * 10;
            var meter = i == 20 ? previous with
            {
                Reset = previous.Reset + 145
            } : previous;
            jitter.Append(Add(at, "jitter" + i, meter));
        }
        File.WriteAllText(Path.Combine(sessions, "jitter.jsonl"), jitter.ToString());
        book.Scan(now);
        Check(book.Windows(now).Count == 5 && book.Collect(previous, now).Count == 40,
            "isolated reset drift is neither a new period nor part of an established one");
        var oldClient = Line("turn_context", now - 15, new
        {
            model = "gpt-6.2-astra",
            effort = "high"
        }) +
            Line("token_usage_record", now - 12, new
            {
                thread_id = thread,
                response_id = "legacy",
                usage = new
                {
                    input_tokens = 400,
                    output_tokens = 20,
                    total_tokens = 420
                }
            }) + Meter(now - 11, current);
        File.WriteAllText(Path.Combine(sessions, "legacy.jsonl"), oldClient);
        book.Scan(now);
        Check(book.Collect(current, now).Any(x => x.Model == "gpt-6.2-astra" && x.Effort == "high"),
            "older response records without model use that turn's context");

        // A raw writer may stop in the middle of a multi-megabyte embedded image.
        // Repeated polls and continuation chunks must not publish the same usage twice.
        string partialRoot = Path.Combine(root, "streaming");
        string rawDir = Directory.CreateDirectory(Path.Combine(partialRoot, "sessions")).FullName;
        string openPath = Path.Combine(rawDir, "partial.jsonl");
        string partialCache = Path.Combine(partialRoot, "cache");
        using var app = new Journal(partialRoot, partialCache);
        var line = Add(now - 2, "final", current);
        File.WriteAllText(openPath, Meta() + Add(now - 30, "first", current) + new string('a', 720000));
        Check(app.ScanUpdates(now) && app.Collect(current, now).Count == 1, "first update is a full scan");
        Check(!app.Scan(now + 1), "incomplete line does not cause idle redraw");
        File.AppendAllText(openPath, "trailing bytes");
        Check(!app.Scan(now + 2), "appending an incomplete image does not redraw");
        File.AppendAllText(openPath, "\n" + line[..20]);
        Check(!app.Scan(now + 3) && app.Collect(current, now + 3).Count == 1, "oversize boundary");
        File.AppendAllText(openPath, line[20..]);
        Check(app.ScanUpdates(now + 4) && app.Collect(current, now + 4).Count == 2, "late newline");
        using (var locked = File.Open(openPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            app.Scan(now + 5);
            Check(app.Faults > 0 && app.Collect(current, now + 5).Count == 2, "locked input keeps last committed view");
        }
        File.AppendAllText(openPath, Add(now - 1, "new", current));
        Check(app.ScanUpdates(now + 6) && app.Faults == 0 && app.Collect(current, now + 6).Count == 3, "resume after lock");
        app.Dispose();
        app.Dispose();
        var conflicts = Path.Combine(partialRoot, "conflicts");
        string overlap = Directory.CreateDirectory(Path.Combine(conflicts, "sessions")).FullName;
        string cacheDir = Path.Combine(conflicts, "cache");
        File.WriteAllText(Path.Combine(overlap, "one.jsonl"), Meta() + Add(now - 100, "same", current) +
            Add(now - 90, "good", current) + Record(now - 80, "pending"));
        File.WriteAllText(Path.Combine(overlap, "two.jsonl"), Meta() + Add(now - 100, "same", other) +
            Add(now - 88, "second", other) + Record(now - 80, "pending"));
        using var ambig = new Journal(conflicts, cacheDir);
        ambig.Scan(now);
        Check(ambig.Collect(current, now).Count == 1 && ambig.Collect(other, now).Count == 1,
            "a response claimed by two windows cannot be charged twice");
        Check(ambig.CountUnknown(now - 100, now - 80) == 1 && ambig.UnknownTokens(now - 100, now + 1) == 1172 && ambig.Uncertain == 2,
            "anonymous unknown diagnostics are unique and upper bound exclusive");
        foreach (var file in Directory.EnumerateFiles(cacheDir, "*.json"))
            File.WriteAllText(file, "{\"Rows\":[null],\"Offset\":12}");
        using var repaired = new Journal(conflicts, cacheDir);
        repaired.ScanUpdates(now);
        Check(repaired.Faults == 0 && repaired.Collect(current, now).Count == 1, "damaged cache is rebuilt");
        File.WriteAllText(Path.Combine(overlap, "one.jsonl"), Meta() + Add(now - 70, "rotation", current));
        repaired.Scan(now);
        Check(repaired.Collect(current, now).Single().Id == Json.Hash("rotation"), "truncate replaces earlier entries");
        // A rotation may reuse both filename and timestamp. A forced scan
        // should catch a changed request even if the trailing meter is identical.
        string rotationFile = Path.Combine(overlap, "one.jsonl");
        var lastWrite = File.GetLastWriteTimeUtc(rotationFile);
        File.WriteAllText(rotationFile, Meta() + Add(now - 70, "replaced", current));
        File.SetLastWriteTimeUtc(rotationFile, lastWrite);
        repaired.Scan(now);
        Check(repaired.Collect(current, now).Single().Id == Json.Hash("replaced"), "same-length rewrite");

        var edges = Path.Combine(root, "edges");
        var left = Directory.CreateDirectory(Path.Combine(edges, "sessions", "a")).FullName;
        var right = Directory.CreateDirectory(Path.Combine(edges, "sessions", "b")).FullName;
        var edgeCache = Path.Combine(edges, "cache");
        var sameName = "same.jsonl";
        string noId(long time) => Add(time, "", current);
        File.WriteAllText(Path.Combine(left, sameName), Meta() + noId(now - 15), Encoding.UTF8);
        File.WriteAllText(Path.Combine(right, sameName), Meta() + noId(now - 14), Encoding.UTF8);
        using (var dest = File.Create(Path.Combine(right, sameName + ".zst")))
        using (var zip = new ZstdSharp.CompressionStream(dest))
            zip.Write(File.ReadAllBytes(Path.Combine(right, sameName)));
        using var edgeBook = new Journal(edges, edgeCache);
        edgeBook.Scan(now);
        Check(edgeBook.Collect(current, now).Count == 2, "same basename in two folders plus compressed mirror");
        using (var warm = new Journal(edges, edgeCache))
        {
            warm.ScanUpdates(now);
            Check(warm.Collect(current, now).Count == 2 && warm.Collect(current, now).All(r => r.Project == folder),
                "BOM metadata survives a warm restore");
        }

        var clockFile = Path.Combine(left, "clock.jsonl");
        File.WriteAllText(clockFile, Add(now, "first-tick", current) +
            Add(now, "same-tick", current with
            {
                Used = 44
            }) +
            Add(now + 4, "skew", current with
            {
                Used = 45
            }) +
            Add(now + 21, "late", current with
            {
                Used = 46
            }), Encoding.UTF8);
        edgeBook.Scan(now);
        Check(edgeBook.Collect(current, now).Count == 4 && edgeBook.LocalLimit?.Used == 44 && edgeBook.Faults == 0,
            "current second included, later seconds excluded");
        edgeBook.ScanUpdates(now + 4);
        Check(edgeBook.Collect(current, now + 4).Count == 5 && edgeBook.LocalLimit?.Used == 45, "short skew becomes visible");
        edgeBook.ScanUpdates(now + 21);
        Check(edgeBook.Collect(current, now + 21).Count == 6 && edgeBook.LocalLimit?.Used == 46, "future record matures without file changes");

        // A live reset between two historical anchors must preserve the raw
        // evidence used for account ownership and both disjoint sets of requests.
        var later = current with
        {
            Reset = current.Reset + 46
        };
        File.WriteAllText(Path.Combine(right, "near.jsonl"), Add(now + 22, "near-anchor", later));
        edgeBook.Scan(now + 22);
        var drifted = current with
        {
            Reset = current.Reset + 22,
            Stamp = now + 22
        };
        var windows = edgeBook.Windows(now + 22, drifted);
        var combined = windows.SelectMany(w => edgeBook.Collect(w, now + 22)).ToList();
        Check(windows.Count == 2 && windows.SequenceEqual(edgeBook.Windows(now + 22)) &&
            edgeBook.Canonical(drifted)?.Reset == current.Reset && edgeBook.Canonical(other) == null &&
            combined.Count == 7 && combined.Select(r => r.Id).Distinct().Count() == 7,
            "nearest live period preserves adjacent quota");

        var errors = Path.Combine(right, "malformed.jsonl");
        File.WriteAllText(errors, Record(now, "bad-cache").Replace("\"cached_input_tokens\":520", "\"cached_input_tokens\":1.2") +
            Record(now, "bad-total").Replace("\"total_tokens\":586", "\"total_tokens\":\"bad\"") +
            Record(now, "bad-reason").Replace("\"output_tokens\":20", "\"output_tokens\":20,\"reasoning_output_tokens\":21") +
            Meter(now, current));
        edgeBook.Scan(now + 22);
        Check(edgeBook.Faults == 3 && edgeBook.Collect(current, now + 22).Count == 6, "malformed counters never inflate usage");

        var contextFile = Path.Combine(left, "settings.jsonl");
        File.WriteAllText(contextFile, Line("turn_context", now, new
        {
            model = "demo",
            effort = "high",
            service_tier = "priority"
        }) +
            Line("event_msg", now, new
            {
                type = "thread_settings_applied",
                thread_settings = new
                {
                    model = "other"
                }
            }) +
            Add(now, "context", current));
        edgeBook.Scan(now + 22);
        Check(edgeBook.Collect(current, now + 22).Any(x => x.Id == Json.Hash("context") && x.Tier == "priority" && x.Effort == "high"),
            "partial settings keep explicit service tier and reasoning effort");

        var detail = Line("token_usage_record", now, new
        {
            response_id = "details",
            model = "gpt-6.3-astra",
            usage = new
            {
                input_tokens = 566,
                output_tokens = 20,
                total_tokens = 586,
                input_tokens_details = new
                {
                    cached_tokens = 520
                },
                output_tokens_details = new
                {
                    reasoning_tokens = 8
                }
            }
        });
        using (var dest = File.Create(Path.Combine(right, "detail.jsonl.zst")))
        using (var zip = new ZstdSharp.CompressionStream(dest))
            zip.Write(Encoding.UTF8.GetBytes(detail + Meter(now, current).TrimEnd()));
        edgeBook.Scan(now + 22);
        var nested = edgeBook.Collect(current, now + 22).Single(x => x.Id == Json.Hash("details"));
        Check(nested.Cache == 520 && nested.Reason == 8 && nested.Total == 586,
            "nested counters and a sealed archive without final newline");
        File.AppendAllText(errors, detail.Replace("\"input_tokens\":566", "\"input_tokens\":566,\"cached_input_tokens\":50"));
        edgeBook.Scan(now + 22);
        Check(edgeBook.Faults == 4, "conflicting nested and flat counters are flagged");
        using var badLimit = JsonDocument.Parse(Meter(now, current).Replace("10080", "4294977376"));
        Check(Limit.Read(badLimit.RootElement.At("payload").At("rate_limits"), now) == null,
            "oversized duration cannot wrap into a valid plan");

        // F03 / L2. The middle bin is within 30 seconds of both outer bins.
        // A physical mirror must not give it four votes instead of two.
        var mirrors = Path.Combine(root, "mirrors");
        var live = Directory.CreateDirectory(Path.Combine(mirrors, "sessions")).FullName;
        var stored = Directory.CreateDirectory(Path.Combine(mirrors, "archived_sessions")).FullName;
        var mirrorCache = Path.Combine(mirrors, "cache");
        foreach (var (name, shift, count) in new[] { ("outer", 50, 3), ("middle", 25, 2), ("base", 0, 3) })
        {
            var rows = new StringBuilder();
            for (int i = 0; i < count; i++)
                rows.Append(Add(now - 130 + i * 12, name + i, current with
                {
                    Reset = next + shift
                }));
            File.WriteAllText(Path.Combine(live, name + ".jsonl"), rows.ToString());
        }
        using var mirrored = new Journal(mirrors, mirrorCache);
        mirrored.ScanUpdates(now);
        string[] PeriodIds(Journal journal) => journal.Windows(now).OrderBy(q => q.Reset)
            .Select(q => q.Reset + "/" + string.Join(",", journal.Collect(q, now).Select(r => r.Id))).ToArray();
        var before = PeriodIds(mirrored);
        Check(before.Length == 2 && mirrored.Collect(current with
        {
            Reset = next + 50
        }, now).Count == 3 &&
            mirrored.Capture(now).Rows.Count == 8, "two distinct anchor populations");
        string copy = Path.Combine(stored, "middle.jsonl.zst");
        using (var dest = File.Create(copy))
        using (var zip = new ZstdSharp.CompressionStream(dest))
            zip.Write(File.ReadAllBytes(Path.Combine(live, "middle.jsonl")));
        mirrored.Scan(now);
        Check(PeriodIds(mirrored).SequenceEqual(before) && mirrored.Readings(now).Count == 8, "mirror has no vote");
        using (var warm = new Journal(mirrors, mirrorCache))
        {
            warm.ScanUpdates(now);
            Check(PeriodIds(warm).SequenceEqual(before), "warm cache with a mirror");
        }
        File.Delete(copy);
        File.Move(Path.Combine(live, "base.jsonl"), Path.Combine(stored, "moved.jsonl"));
        mirrored.Scan(now);
        Check(PeriodIds(mirrored).SequenceEqual(before), "removing a mirror and moving a log preserve each ID set");

        // F03 / L4. The third request belongs to the observed late reset even
        // though it falls outside the canonical reset's 10-second allowance.
        var boundary = Path.Combine(root, "boundary");
        var trace = Path.Combine(Directory.CreateDirectory(Path.Combine(boundary, "sessions")).FullName, "drift.jsonl");
        var first = current with
        {
            Reset = now - 100
        };
        var second = current with
        {
            Reset = now - 80
        };
        File.WriteAllText(trace, Add(now - 200, "early", first) + Add(now - 180, "middle", first) + Add(now - 85, "late", second));
        using var drift = new Journal(boundary, Path.Combine(boundary, "cache"));
        drift.Scan(now);
        Check(drift.Windows(now).Single().Reset == first.Reset && drift.Collect(first, now).Count == 3 &&
            drift.Collect(first, now).SequenceEqual(drift.Collect(second, now)) && drift.Uncertain == 0,
            "equivalent anchors return the same three responses");
        Check(drift.CollectRange(second, now, now - 180, now - 85).Single().Id == Json.Hash("middle"),
            "task selection uses an explicit half-open interval");
        File.AppendAllText(trace, Add(now - 190, "conflict", first with
        {
            Reset = first.Reset - 20
        }) +
            Add(now - 190, "conflict", second));
        drift.Scan(now);
        Check(drift.Collect(first, now).Count == 3 && drift.CountUnknown(now - 200, now) == 1,
            "incompatible claims remain unresolved even when both fit the winning reset");

        // F12 / L3. Rewrite a row outside each sampled block, then append. Even
        // if polling has already accepted the new size, F5 must replay the prefix.
        var rewrite = Path.Combine(root, "rewrite");
        var pathToLog = Path.Combine(Directory.CreateDirectory(Path.Combine(rewrite, "sessions")).FullName, "edit.jsonl");
        var rewriteCache = Path.Combine(rewrite, "cache");
        string noise = Line("response_item", now - 200, new
        {
            text = new string('x', 5400)
        });
        string usage = Add(now - 80, "row-a", current);
        string original = noise + usage + noise + noise + noise;
        File.WriteAllText(pathToLog, original);
        using var edited = new Journal(rewrite, rewriteCache);
        edited.ScanUpdates(now);
        string corrected = original.Replace("\"input_tokens\":566", "\"input_tokens\":966")
            .Replace("\"total_tokens\":586", "\"total_tokens\":986");
        File.WriteAllText(pathToLog, corrected + Add(now - 40, "row-b", current));
        edited.ScanUpdates(now + 30);
        Check(edited.Collect(current, now + 30).Count == 2, "polling consumed the append before F5");
        edited.Scan(now + 30);
        long revision = edited.Revision;
        Check(!edited.Scan(now + 30) && edited.Revision == revision, "a repeated deep scan is stable");
        using (var clean = new Journal(rewrite, Path.Combine(rewrite, "clean")))
        {
            clean.ScanUpdates(now + 30);
            Check(edited.Collect(current, now + 30).SequenceEqual(clean.Collect(current, now + 30)) &&
                edited.Collect(current, now + 30).Sum(r => r.Total) == 1572 && edited.Faults == 0,
                "deep scan repairs a previously accepted prefix");
        }
        // F13. An independent reading changes the snapshot without adding a request.
        File.AppendAllText(pathToLog, Meter(now + 31, current with
        {
            Used = 67
        }));
        edited.ScanUpdates(now + 60);
        var captured = edited.Capture(now + 60);
        Check(captured.Revision > revision && captured.Faults == 0 && captured.Readings.Last().Used == 67 &&
            captured.Rows.Count == 2 && captured.Rows.All(r => r.Meter?.Used == 42), "independent meter event");
        long future = now + Journal.HistorySeconds + 100;
        edited.Scan(future);
        Check(edited.Readings(future).Count == 0 && edited.Windows(future).Count == 0, "expired readings and requests");
        using var rewound = new Journal(rewrite, rewriteCache);
        rewound.ScanUpdates(now + 60);
        edited.ScanUpdates(now + 60);
        Check(rewound.Readings(now + 60).SequenceEqual(captured.Readings) &&
            rewound.Collect(current, now + 60).SequenceEqual(captured.Rows) &&
            edited.Readings(now + 60).SequenceEqual(captured.Readings) && edited.Collect(current, now + 60).Count == 2,
            "a clock rollback restores expired rows in memory and across startup");
    }
}
